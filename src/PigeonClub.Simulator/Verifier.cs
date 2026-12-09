using System.Globalization;
using System.Text.Json.Nodes;

namespace PigeonClub.Simulator;

/// <param name="RejectedEvents">
/// Events the app answered with a final non-2xx (4xx). Every generated or scenario event is valid protocol, so a
/// rejection is a failure, not a warning: the examiner's checker would see a missing event too.
/// </param>
public sealed record VerifyReport(string Scenario, int Races, int Mismatches, int RejectedEvents, bool DeliveryFailed)
{
    public bool Ok => Mismatches == 0 && RejectedEvents == 0 && !DeliveryFailed;
}

/// <summary>Posts a scenario's events, GETs results for every expected race, prints a diff per race.</summary>
public sealed class Verifier(HttpClient http, string baseUrl, EventSender sender, TextWriter output)
{
    private readonly string _base = baseUrl.TrimEnd('/');

    public async Task<VerifyReport> RunAsync(Scenario s, CancellationToken ct = default)
    {
        output.WriteLine($"== {s.Name}: {s.Events.Count} events, {s.Expected.Count} race(s) ==");
        int accepted = 0, rejected = 0, failed = 0, duplicates = 0;
        foreach (var ev in s.Events)
        {
            var r = await sender.PostAsync(ev, ct);
            switch (r.Outcome)
            {
                case PostOutcome.Accepted:
                    accepted++;
                    if (r.Body.Contains("duplicate", StringComparison.OrdinalIgnoreCase)) duplicates++;
                    break;
                case PostOutcome.Rejected:
                    if (rejected++ < 5) output.WriteLine($"  ERROR event rejected with {r.StatusCode}: {EventSender.Trim(r.Body)} :: {ev.ToJsonString()}");
                    break;
                default:
                    if (failed++ < 5) output.WriteLine($"  ERROR event not delivered after {r.Attempts} attempts (last status {r.StatusCode}): {ev.ToJsonString()}");
                    break;
            }
        }
        output.WriteLine($"  posted: {accepted} accepted ({duplicates} reported as duplicate), {rejected} rejected (4xx), {failed} undeliverable");

        int mismatches = 0;
        foreach (var race in s.Expected)
        {
            var (ok, lines) = await CheckRaceAsync(race, ct);
            if (!ok) mismatches++;
            foreach (var l in lines) output.WriteLine(l);
        }
        var report = new VerifyReport(s.Name, s.Expected.Count, mismatches, rejected, failed > 0);
        output.WriteLine(report.Ok
            ? $"  PASS {s.Name}: {s.Expected.Count} race(s) match"
            : $"  FAIL {s.Name}: {mismatches} of {s.Expected.Count} race(s) differ" +
              $"{(rejected > 0 ? $", {rejected} event(s) rejected" : "")}{(failed > 0 ? ", some events undeliverable" : "")}");
        return report;
    }

    private async Task<(bool Ok, List<string> Lines)> CheckRaceAsync(RaceExpectation race, CancellationToken ct)
    {
        var lines = new List<string>();
        string url = $"{_base}/races/{Uri.EscapeDataString(race.RaceId)}/results";
        List<ExpectedResult> actual;
        try
        {
            using var resp = await http.GetAsync(url, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            if ((int)resp.StatusCode != 200)
            {
                lines.Add($"  race {race.RaceId}: MISMATCH — GET results returned {(int)resp.StatusCode}: {EventSender.Trim(body)}");
                return (false, lines);
            }
            actual = ParseResults(body);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or FormatException or InvalidOperationException or System.Text.Json.JsonException)
        {
            lines.Add($"  race {race.RaceId}: MISMATCH — could not read results: {ex.Message}");
            return (false, lines);
        }

        var exp = race.Results;
        if (SameResults(exp, actual))
        {
            lines.Add($"  race {race.RaceId}: OK ({exp.Count} bird(s))");
            return (true, lines);
        }
        lines.Add($"  race {race.RaceId}: MISMATCH (expected {exp.Count}, got {actual.Count})");
        lines.Add($"      {"#",3}  {"expected",-30} {"actual",-30}");
        for (int i = 0; i < Math.Max(exp.Count, actual.Count); i++)
        {
            string e = i < exp.Count ? $"{exp[i].Ring} {Fmt(exp[i].SpeedMPerMin)}" : "-";
            string a = i < actual.Count ? $"{actual[i].Ring} {Fmt(actual[i].SpeedMPerMin)}" : "-";
            bool rowOk = i < exp.Count && i < actual.Count && exp[i].Ring == actual[i].Ring && exp[i].SpeedMPerMin == actual[i].SpeedMPerMin;
            lines.Add($"    {(rowOk ? " " : "!")} {i + 1,3}  {e,-30} {a,-30}");
        }
        var missing = exp.Select(x => x.Ring).Except(actual.Select(x => x.Ring)).ToList();
        var extra = actual.Select(x => x.Ring).Except(exp.Select(x => x.Ring)).ToList();
        if (missing.Count > 0) lines.Add($"      missing in app: {string.Join(", ", missing)}");
        if (extra.Count > 0) lines.Add($"      not expected:   {string.Join(", ", extra)}");
        return (false, lines);
    }

    /// <summary>Same birds in the same order with the same speeds (decimal equality: 1099.2 == 1099.20).</summary>
    public static bool SameResults(IReadOnlyList<ExpectedResult> expected, IReadOnlyList<ExpectedResult> actual) =>
        expected.SequenceEqual(actual);

    private static string Fmt(decimal d) => d.ToString("0.00", CultureInfo.InvariantCulture);

    public static List<ExpectedResult> ParseResults(string body)
    {
        var arr = JsonNode.Parse(body) as JsonArray ?? throw new FormatException("results body is not a JSON array");
        return arr.Select(n => new ExpectedResult(
            n?["ring"]?.GetValue<string>() ?? throw new FormatException("result item without 'ring'"),
            Scenario.ReadDecimal(n["speed_m_per_min"] ?? throw new FormatException("result item without 'speed_m_per_min'"))))
            .ToList();
    }
}
