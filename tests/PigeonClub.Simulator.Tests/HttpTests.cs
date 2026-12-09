using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using PigeonClub.Simulator;

namespace PigeonClub.Simulator.Tests;

/// <summary>In-process fake of the app (no sockets): scripted POST /events answers, canned results per race.</summary>
internal sealed class FakeApp : HttpMessageHandler
{
    public readonly ConcurrentQueue<string> Posted = new();
    public readonly Queue<Func<HttpResponseMessage>> Script = new();   // consumed by POSTs first, then default 200
    public readonly Dictionary<string, string> Results = new();
    public int Gets;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        string path = req.RequestUri!.AbsolutePath;
        if (req.Method == HttpMethod.Get && path == "/health") return new HttpResponseMessage(HttpStatusCode.OK);
        if (req.Method == HttpMethod.Post && path == "/events")
        {
            string body = await req.Content!.ReadAsStringAsync(ct);
            if (Script.TryDequeue(out var next)) return next();
            Posted.Enqueue(body);
            return Json(HttpStatusCode.OK, """{"status":"accepted"}""");
        }
        if (req.Method == HttpMethod.Get && path.StartsWith("/races/") && path.EndsWith("/results"))
        {
            Gets++;
            string id = Uri.UnescapeDataString(path["/races/".Length..^"/results".Length]);
            return Results.TryGetValue(id, out var r) ? Json(HttpStatusCode.OK, r) : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    public static HttpResponseMessage Json(HttpStatusCode code, string body) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public static string ResultsJson(IEnumerable<ExpectedResult> rs)
    {
        var a = new JsonArray();
        foreach (var r in rs) a.Add(new JsonObject { ["ring"] = r.Ring, ["speed_m_per_min"] = r.SpeedMPerMin });
        return a.ToJsonString();
    }
}

public class HttpTests
{
    private const string Url = "http://app.test:8080";
    private static readonly JsonObject Ev = new() { ["type"] = "power_on", ["timer_id"] = "t", ["seq"] = 1, ["clock"] = "2026-06-01T07:00:00Z" };

    [Fact]
    public async Task Sender_retries_5xx_and_network_errors_then_succeeds()
    {
        var app = new FakeApp();
        app.Script.Enqueue(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        app.Script.Enqueue(() => throw new HttpRequestException("connection refused"));
        app.Script.Enqueue(() => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var sender = new EventSender(new HttpClient(app), Url, 10, _ => TimeSpan.Zero);
        var r = await sender.PostAsync(Ev);
        Assert.Equal(PostOutcome.Accepted, r.Outcome);
        Assert.Equal(4, r.Attempts);
        Assert.Single(app.Posted);
        Assert.Equal(Ev.ToJsonString(), app.Posted.Single());
    }

    [Fact]
    public async Task Sender_does_not_retry_400_and_gives_up_after_max_attempts()
    {
        var app = new FakeApp();
        app.Script.Enqueue(() => FakeApp.Json(HttpStatusCode.BadRequest, """{"error":"bad"}"""));
        var sender = new EventSender(new HttpClient(app), Url, 3, _ => TimeSpan.Zero);
        var r = await sender.PostAsync(Ev);
        Assert.Equal(PostOutcome.Rejected, r.Outcome);
        Assert.Equal(1, r.Attempts);

        for (int i = 0; i < 5; i++) app.Script.Enqueue(() => new HttpResponseMessage(HttpStatusCode.BadGateway));
        r = await sender.PostAsync(Ev);
        Assert.Equal(PostOutcome.Failed, r.Outcome);
        Assert.Equal(3, r.Attempts);
    }

    [Fact]
    public async Task Verify_passes_when_app_returns_expected_and_fails_on_a_one_cent_difference()
    {
        var s = Scenario.Generate(WorldConfig.ForVerify(2), 3, out _);
        var app = new FakeApp();
        foreach (var race in s.Expected) app.Results[race.RaceId] = FakeApp.ResultsJson(race.Results);
        var http = new HttpClient(app);
        var output = new StringWriter();
        var verifier = new Verifier(http, Url, new EventSender(http, Url, 3, _ => TimeSpan.Zero), output);

        var ok = await verifier.RunAsync(s);
        Assert.True(ok.Ok, output.ToString());
        Assert.Equal(s.Events.Count, app.Posted.Count);
        Assert.Equal(s.Events.Select(e => e.ToJsonString()), app.Posted.ToArray());

        var victim = s.Expected.First(r => r.Results.Count > 0);
        var wrong = victim.Results.Select((r, i) => i == 0 ? r with { SpeedMPerMin = r.SpeedMPerMin - 0.01m } : r).ToList();
        app.Results[victim.RaceId] = FakeApp.ResultsJson(wrong);
        output.GetStringBuilder().Clear();
        var bad = await verifier.RunAsync(s);
        Assert.False(bad.Ok);
        Assert.Equal(1, bad.Mismatches);
        Assert.Contains($"race {victim.RaceId}: MISMATCH", output.ToString());
    }

    [Fact]
    public async Task Verify_treats_404_and_extra_birds_as_mismatch()
    {
        var s = Scenario.Generate(WorldConfig.ForVerify(2), 2, out _);
        var app = new FakeApp();
        var first = s.Expected[0];
        app.Results[first.RaceId] = FakeApp.ResultsJson(first.Results.Append(new ExpectedResult("UA-nobody", 1.00m)));
        // second race: no results registered → 404
        var http = new HttpClient(app);
        var output = new StringWriter();
        var report = await new Verifier(http, Url, new EventSender(http, Url, 3, _ => TimeSpan.Zero), output).RunAsync(s);
        Assert.Equal(2, report.Mismatches);
        Assert.Contains("not expected:   UA-nobody", output.ToString());
        Assert.Contains("returned 404", output.ToString());
    }

    [Fact]
    public async Task Verify_fails_with_exit_1_when_the_app_rejects_an_event_even_if_results_match()
    {
        var s = Scenario.Generate(WorldConfig.ForVerify(2), 2, out _);
        var app = new FakeApp();
        foreach (var race in s.Expected) app.Results[race.RaceId] = FakeApp.ResultsJson(race.Results);
        app.Script.Enqueue(() => FakeApp.Json(HttpStatusCode.BadRequest, """{"error":"bad"}"""));
        var http = new HttpClient(app);
        var output = new StringWriter();

        var report = await new Verifier(http, Url, new EventSender(http, Url, 3, _ => TimeSpan.Zero), output).RunAsync(s);

        Assert.Equal(0, report.Mismatches);
        Assert.Equal(1, report.RejectedEvents);
        Assert.False(report.Ok);
        Assert.Contains("ERROR event rejected with 400", output.ToString());
        Assert.Contains("1 event(s) rejected", output.ToString());
        Assert.Equal(1, Cli.ExitCode([report]));
        Assert.Equal(0, Cli.ExitCode([report with { RejectedEvents = 0 }]));
        Assert.Equal(2, Cli.ExitCode([report with { DeliveryFailed = true }]));
    }

    [Fact]
    public async Task Cli_verify_exit_codes()
    {
        // generate → file → load: the CLI file path is the same as the reviewer's
        string dir = Directory.CreateTempSubdirectory().FullName;
        string file = Path.Combine(dir, "gen.json");
        var outw = new StringWriter();
        Assert.Equal(0, await Cli.MainAsync(["generate", "--seed", "5", "--races", "2", "--out", file], outw, outw));
        var loaded = Scenario.Load(file);
        Assert.Equal(2, loaded.Expected.Count);
        Assert.Equal(2, await Cli.MainAsync(["verify", "--generate"], outw, outw));            // no --url
        Assert.Equal(2, await Cli.MainAsync(["verify", "--url", Url], outw, outw));            // no source
        Assert.Equal(2, await Cli.MainAsync(["bogus"], outw, outw));
    }

    [Fact]
    public async Task Live_runner_sends_races_persists_index_and_resumes()
    {
        string state = Directory.CreateTempSubdirectory().FullName;
        var world = WorldConfig.ForVerify(8) with { Namespace = "live8", Cheating = true };
        var app = new FakeApp();
        app.Script.Enqueue(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));  // first POST fails once
        var http = new HttpClient(app);
        var log = new StringWriter();
        Task NoDelay(TimeSpan _, CancellationToken __) => Task.CompletedTask;

        var r1 = new LiveRunner(http, new LiveOptions(Url, world, state, TimeSpan.Zero, MaxRaces: 2), log, NoDelay);
        await r1.RunAsync(CancellationToken.None);
        Assert.Equal(2, r1.LoadNextRace());
        var season = new Season(world);
        var expected = Enumerable.Range(0, 3).SelectMany(_ => season.Next().Events).Select(e => e.ToJsonString()).ToList();
        int firstTwo = expected.Count - new Season(world).Let(s => { s.FastForward(2); return s.Next().Events.Count; });
        Assert.Equal(expected.Take(firstTwo), app.Posted.ToArray());

        var r2 = new LiveRunner(http, new LiveOptions(Url, world, state, TimeSpan.Zero, MaxRaces: 1), log, NoDelay);
        await r2.RunAsync(CancellationToken.None);
        Assert.Equal(3, r2.LoadNextRace());
        Assert.Equal(expected, app.Posted.ToArray());   // race 3 continued exactly where race 2 ended
        Assert.Contains("resuming at race 3", log.ToString());
    }

    [Fact]
    public async Task Live_log_points_the_reader_to_the_audit_of_every_race_with_a_rewound_finish()
    {
        var world = WorldConfig.ForVerify(11) with { Namespace = "live11", Cheating = true, CheatLoft = 2 };
        var season = new Season(world);
        var days = Enumerable.Range(0, 10).Select(_ => season.Next()).ToList();
        var cheatedRaces = days.Where(d => d.Truth.Faults.CheatVariant is not null).Select(d => d.Truth.RaceId).ToList();
        Assert.NotEmpty(cheatedRaces);

        var app = new FakeApp();   // no results registered: the pointer must not depend on GET /results succeeding
        var log = new StringWriter();
        string state = Directory.CreateTempSubdirectory().FullName;
        await new LiveRunner(new HttpClient(app), new LiveOptions(Url, world, state, TimeSpan.Zero, MaxRaces: days.Count), log,
            (_, _) => Task.CompletedTask).RunAsync(CancellationToken.None);

        string text = log.ToString();
        Assert.Contains("cheating loft=live11-loft-02 (each race day it either sets its timer clock back", text);
        Assert.Contains("PRE_OUTAGE_DEVIATION or CHECK_MISMATCH", text);
        Assert.Contains("CLOCK_REGRESSION", text);
        Assert.Contains("GET /races/{race_id}/audit", text);
        foreach (var id in cheatedRaces) Assert.Contains($"see {Url}/races/{id}/audit", text);
        foreach (var id in days.Select(d => d.Truth.RaceId).Except(cheatedRaces)) Assert.DoesNotContain($"races/{id}/audit", text);
    }
}

internal static class Ext
{
    public static TR Let<T, TR>(this T x, Func<T, TR> f) => f(x);
}
