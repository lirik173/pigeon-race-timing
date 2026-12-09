using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using PigeonClub.Api;

var builder = WebApplication.CreateBuilder(args);

// Storage: Postgres when a connection string is configured (compose), otherwise in-memory (tests / quick local run).
var connectionString = builder.Configuration.GetConnectionString("Pigeon");
if (!string.Equals(builder.Configuration["Storage"], "memory", StringComparison.OrdinalIgnoreCase)
    && !string.IsNullOrWhiteSpace(connectionString))
{
    builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
    builder.Services.AddSingleton<IEventStore, PostgresEventStore>();
}
else
{
    builder.Services.AddSingleton<IEventStore, InMemoryEventStore>();
}

builder.Services.AddSingleton<ReportService>();
builder.Services.AddHostedService<StoreInitializer>();
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower));
});

var app = builder.Build();

app.UseStoreUnavailableAs503();

// GET / → wwwroot/index.html: the audit page (SPEC §5). Static, dependency-free; it only calls the JSON endpoints below.
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", async (IEventStore store, CancellationToken ct) =>
    await store.PingAsync(ct)
        ? Results.Ok(new { status = "ok" })
        : Results.Json(new { status = "db_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable));

app.MapPost("/events", async (HttpRequest request, IEventStore store, CancellationToken ct) =>
{
    IncomingEvent incoming;
    try
    {
        using var doc = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
        incoming = EventParser.ParseIncoming(doc.RootElement);
    }
    catch (JsonException ex)
    {
        return Results.BadRequest(new { status = "rejected", reason = $"body is not valid JSON: {ex.Message}" });
    }
    catch (EventFormatException ex)
    {
        return Results.BadRequest(new { status = "rejected", reason = ex.Message });
    }

    var outcome = await store.AppendAsync(incoming, ct);
    return Results.Ok(new { status = outcome == AppendOutcome.Accepted ? "accepted" : "duplicate" });
});

app.MapGet("/races", async (ReportService reports, int? limit, CancellationToken ct) =>
    Results.Ok(await reports.ListSummariesAsync(RaceListLimit.Clamp(limit), ct)));

// /races/{race_id}/results and /races/{race_id}/audit; a catch-all because a race id may contain '/' (RacePath).
app.MapGet("/races/{**path}", async (string? path, ReportService reports, CancellationToken ct) =>
{
    if (!RacePath.TryParse(path, out var raceId, out var view))
    {
        return Results.NotFound();
    }

    var report = await reports.GetReportAsync(raceId, ct);
    if (report is null)
    {
        return Results.NotFound(new { status = "unknown_race", race_id = raceId });
    }

    // The audit serialises the Domain report as is: it is the audit contract by design (SPEC §5), so renaming a
    // property of RaceReport changes the API.
    return view == RaceView.Results ? Results.Ok(report.Results.Select(ResultDto.From).ToList()) : Results.Ok(report);
});

app.Run();

public partial class Program;
