using System.Net;
using System.Text;
using System.Text.Json;

namespace PigeonClub.Api.Tests;

/// <summary>
/// Runs every black-box scenario in <c>tests/scenarios/*.json</c> (SPEC §6) against the real HTTP pipeline with the
/// in-memory store: posts the events in file order, then compares each expected race result exactly
/// (same rings, same order, same speeds). Passes vacuously when the folder is empty or absent.
/// </summary>
public class ScenarioTests
{
    private const string None = "(no scenarios found)";

    public static IEnumerable<object[]> Scenarios()
    {
        var dir = FindScenarioDir();
        var files = dir is null
            ? []
            : Directory.GetFiles(dir, "*.json").Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal).ToList();
        if (files.Count == 0)
        {
            yield return [None];
            yield break;
        }

        foreach (var f in files)
        {
            yield return [f];
        }
    }

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task Scenario_results_match_expected(string file)
    {
        if (file == None)
        {
            return;
        }

        var path = Path.Combine(FindScenarioDir()!, file);
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var root = doc.RootElement;

        await using var factory = new ApiFactory();
        using var client = factory.CreateClient();

        var index = 0;
        foreach (var evt in root.GetProperty("events").EnumerateArray())
        {
            var response = await client.PostAsync("/events", new StringContent(evt.GetRawText(), Encoding.UTF8, "application/json"));
            Assert.True((int)response.StatusCode < 500, $"{file}: event #{index} got {(int)response.StatusCode}: {evt.GetRawText()}");
            index++;
        }

        var failures = new List<string>();
        foreach (var race in root.GetProperty("expected").EnumerateObject())
        {
            var response = await client.GetAsync($"/races/{Uri.EscapeDataString(race.Name)}/results");
            var body = await response.Content.ReadAsStringAsync();
            if (response.StatusCode != HttpStatusCode.OK)
            {
                failures.Add($"race {race.Name}: HTTP {(int)response.StatusCode} {body}");
                continue;
            }

            var expected = Normalize(race.Value);
            var actual = Normalize(JsonDocument.Parse(body).RootElement);
            if (!expected.SequenceEqual(actual))
            {
                var audit = await (await client.GetAsync($"/races/{Uri.EscapeDataString(race.Name)}/audit")).Content.ReadAsStringAsync();
                failures.Add(
                    $"race {race.Name}:\n  expected {string.Join(", ", expected)}\n  actual   {string.Join(", ", actual)}\n  audit {audit}");
            }
        }

        Assert.True(failures.Count == 0, $"{file}:\n" + string.Join("\n", failures));
    }

    private static List<string> Normalize(JsonElement array) =>
        array.EnumerateArray()
            .Select(e => e.GetProperty("ring").GetString() + "="
                         + e.GetProperty("speed_m_per_min").GetDecimal().ToString("0.00", System.Globalization.CultureInfo.InvariantCulture))
            .ToList();

    private static string? FindScenarioDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "tests", "scenarios");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            if (File.Exists(Path.Combine(dir.FullName, "AGENTS.md")))
            {
                return null;
            }
        }

        return null;
    }
}
