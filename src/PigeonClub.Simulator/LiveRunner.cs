using System.Text.Json;
using System.Text.Json.Nodes;

namespace PigeonClub.Simulator;

public sealed record LiveOptions(
    string AppUrl,
    WorldConfig World,
    string StateDir,
    TimeSpan RaceInterval,
    int MaxRaces = -1,                 // -1 = forever
    bool WaitForHealth = true);

/// <summary>
/// `run` mode for docker compose: waits for the app, then sends one race day per interval forever.
/// Restart-safe: the next race index is persisted in the state dir after a race is fully delivered; on start the
/// season is replayed deterministically up to that index, so timer seq and clocks continue exactly. If the state is
/// lost the season restarts from race 1 and re-sends identical events, which the app dedupes.
/// </summary>
public sealed class LiveRunner(HttpClient http, LiveOptions opt, TextWriter log, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    public string StateFile => Path.Combine(opt.StateDir, $"sim-state-{opt.World.Namespace}.json");

    public int LoadNextRace()
    {
        try
        {
            if (!File.Exists(StateFile)) return 0;
            var n = JsonNode.Parse(File.ReadAllText(StateFile));
            return n?["next_race"]?.GetValue<int>() ?? 0;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or FormatException)
        {
            log.WriteLine($"state file unreadable ({ex.Message}); starting from race 1 (re-sent events are deduplicated by the app)");
            return 0;
        }
    }

    private void SaveNextRace(int next)
    {
        Directory.CreateDirectory(opt.StateDir);
        string tmp = StateFile + ".tmp";
        File.WriteAllText(tmp, new JsonObject { ["namespace"] = opt.World.Namespace, ["seed"] = opt.World.Seed, ["next_race"] = next }.ToJsonString());
        File.Move(tmp, StateFile, overwrite: true);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        string baseUrl = opt.AppUrl.TrimEnd('/');
        if (opt.WaitForHealth) await WaitForHealthAsync(baseUrl, ct);

        var season = new Season(opt.World);
        int start = LoadNextRace();
        season.FastForward(start);
        log.WriteLine($"simulator live: app={baseUrl} namespace={opt.World.Namespace} seed={opt.World.Seed} " +
                      $"lofts={opt.World.Lofts} birds/loft={opt.World.BirdsPerLoft} interval={opt.RaceInterval.TotalSeconds}s " +
                      $"cheating loft={CheatingLoftDescription()} resuming at race {start + 1}");

        var sender = new EventSender(http, baseUrl, maxAttempts: 0, EventSender.DefaultBackoff, log);
        int sent = 0;
        while (!ct.IsCancellationRequested && (opt.MaxRaces < 0 || sent < opt.MaxRaces))
        {
            var day = season.Next();
            var started = DateTime.UtcNow;
            var pause = day.Events.Count > 0 ? opt.RaceInterval * 0.8 / day.Events.Count : TimeSpan.Zero;
            int rejected = 0;
            foreach (var ev in day.Events)
            {
                var r = await sender.PostAsync(ev, ct);
                if (r.Outcome == PostOutcome.Rejected && rejected++ < 3)
                    log.WriteLine($"  app rejected event with {r.StatusCode}: {EventSender.Trim(r.Body)} :: {ev.ToJsonString()}");
                if (pause > TimeSpan.Zero) await _delay(pause, ct);
            }
            SaveNextRace(season.NextIndex);
            sent++;
            await CompareAsync(baseUrl, day, ct);

            var rest = opt.RaceInterval - (DateTime.UtcNow - started);
            if (rest > TimeSpan.Zero && (opt.MaxRaces < 0 || sent < opt.MaxRaces)) await _delay(rest, ct);
        }
    }

    /// <summary>The cheater exists so the audit (SPEC §5) has something to show; say where to look.</summary>
    private string CheatingLoftDescription() => opt.World.Cheating
        ? $"{opt.World.Namespace}-loft-{opt.World.CheatLoft:D2} (each race day it either sets its timer clock back " +
          "minutes before its birds come home, exposed by the judge's after-race clock_check as PRE_OUTAGE_DEVIATION " +
          "or CHECK_MISMATCH, or rewinds single finishes behind an earlier event, exposed as CLOCK_REGRESSION; " +
          "GET /races/{race_id}/audit shows the evidence)"
        : "none";

    private async Task CompareAsync(string baseUrl, RaceDay day, CancellationToken ct)
    {
        var t = day.Truth;
        log.WriteLine($"race {t.RaceId} (release {Iso.Format(t.ReleaseAt)}): {day.Events.Count} events sent; faults: {t.Faults}");
        if (t.Faults.CheatVariant is { } variant)
            log.WriteLine($"  cheating loft falsified its clock ({variant}, {t.Faults.CheatedArrivals} finish(es) affected) — " +
                          $"see {baseUrl}/races/{Uri.EscapeDataString(t.RaceId)}/audit");
        try
        {
            using var resp = await http.GetAsync($"{baseUrl}/races/{Uri.EscapeDataString(t.RaceId)}/results", ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode) { log.WriteLine($"  results: HTTP {(int)resp.StatusCode}"); return; }
            var actual = Verifier.ParseResults(body);
            log.WriteLine(Verifier.SameResults(day.Expected, actual)
                ? $"  app results match the simulated truth ({actual.Count} bird(s))"
                : $"  app results differ from the simulated truth: truth=[{string.Join(", ", day.Expected.Select(e => $"{e.Ring} {e.SpeedMPerMin}"))}] app=[{string.Join(", ", actual.Select(e => $"{e.Ring} {e.SpeedMPerMin}"))}]");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or FormatException or JsonException or InvalidOperationException)
        {
            log.WriteLine($"  could not read results: {ex.Message}");
        }
    }

    private async Task WaitForHealthAsync(string baseUrl, CancellationToken ct)
    {
        var since = DateTime.UtcNow;
        var lastLog = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var resp = await http.GetAsync($"{baseUrl}/health", ct);
                if (resp.IsSuccessStatusCode) return;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { }
            if (DateTime.UtcNow - lastLog > HealthLogInterval)
            {
                log.WriteLine($"waiting for {baseUrl}/health ({(int)(DateTime.UtcNow - since).TotalSeconds}s)…");
                lastLog = DateTime.UtcNow;
            }
            await _delay(HealthPollInterval, ct);
        }
    }

    // live mode waits for the app forever (compose may start it later), logging now and then
    private static readonly TimeSpan HealthPollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan HealthLogInterval = TimeSpan.FromSeconds(10);
}
