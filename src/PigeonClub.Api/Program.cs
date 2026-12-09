using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using PigeonClub.Api;
using PigeonClub.Domain;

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

app.MapGet("/", () => Results.Json(new
{
    service = "pigeon-club",
    endpoints = new[]
    {
        "POST /events",
        "GET /races",
        "GET /races/{race_id}/results",
        "GET /races/{race_id}/audit",
        "GET /health",
    },
}));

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
        incoming = EventParser.Parse(doc.RootElement);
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

app.MapGet("/races", async (IEventStore store, ReportService reports, int? limit, CancellationToken ct) =>
{
    var races = await store.ListRacesAsync(Math.Clamp(limit ?? 100, 1, 1000), ct);
    var list = new List<object>(races.Count);
    foreach (var race in races)
    {
        var report = await reports.ComputeAsync(race, ct);
        list.Add(new
        {
            race_id = race.RaceId,
            release_at = race.ReleaseAt,
            entries = race.Entries.Count,
            finished = report.Results.Count,
        });
    }

    return Results.Ok(list);
});

app.MapGet("/races/{raceId}/results", async (string raceId, ReportService reports, CancellationToken ct) =>
{
    var report = await reports.GetReportAsync(raceId, ct);
    return report is null
        ? Results.NotFound(new { status = "unknown_race", race_id = raceId })
        : Results.Ok(report.Results.Select(ResultDto.From).ToList());
});

app.MapGet("/races/{raceId}/audit", async (string raceId, ReportService reports, CancellationToken ct) =>
{
    var report = await reports.GetReportAsync(raceId, ct);
    return report is null
        ? Results.NotFound(new { status = "unknown_race", race_id = raceId })
        : Results.Ok(report);
});

app.Run();

/// <summary>Exact result shape from docs/TASK.md: <c>{"ring": "...", "speed_m_per_min": 1234.56}</c>.</summary>
internal sealed record ResultDto(
    [property: JsonPropertyName("ring")] string Ring,
    [property: JsonPropertyName("speed_m_per_min")] decimal SpeedMPerMin)
{
    // Strip trailing zeros (1234.50 → 1234.5) so the number prints the way most JSON producers print it.
    public static ResultDto From(RaceResult r) => new(r.Ring, r.SpeedMPerMin / 1.0000000000000000000000000000m);
}

/// <summary>Creates the schema (retrying until the DB is reachable) before the server starts listening.</summary>
internal sealed class StoreInitializer(IEventStore store) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken) => store.InitializeAsync(cancellationToken);

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public partial class Program;
