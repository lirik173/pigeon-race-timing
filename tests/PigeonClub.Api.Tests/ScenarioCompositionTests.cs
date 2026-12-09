using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace PigeonClub.Api.Tests;

/// <summary>
/// SPEC §6 ("race ids must be unique across files") extended to every id that is a dedupe or identity key
/// (SPEC §3, §4.2): timer ids (dedupe key <c>(timer_id, seq)</c>), rings (ring components are global) and race ids.
/// Only then can all scenario files be sent to ONE app (one store), as <c>verify --dir</c> does.
/// </summary>
public class ScenarioCompositionTests
{
    private sealed record ScenarioIds(string File, HashSet<string> Timers, HashSet<string> Rings, HashSet<string> Races, HashSet<string> Lofts);

    [Fact]
    public void Scenario_files_use_globally_unique_timer_ids_rings_and_race_ids()
    {
        var files = LoadAll();
        if (files.Count == 0)
        {
            return;
        }

        var ids = files.Select(f => Collect(f.File, f.Root)).ToList();
        var clashes = new List<string>();
        Check("timer id", s => s.Timers);
        Check("ring", s => s.Rings);
        Check("race id", s => s.Races);

        // A timer id equal to another file's loft id would switch that race's loft filter (SPEC §4.3) when shared.
        foreach (var a in ids)
        {
            foreach (var b in ids.Where(b => b.File != a.File))
            {
                clashes.AddRange(a.Timers.Intersect(b.Lofts, StringComparer.Ordinal)
                    .Select(t => $"timer id '{t}' of {a.File} is a loft id in {b.File}"));
            }
        }

        Assert.True(clashes.Count == 0, string.Join("\n", clashes));

        void Check(string what, Func<ScenarioIds, HashSet<string>> select)
        {
            var owners = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var s in ids)
            {
                foreach (var id in select(s))
                {
                    if (!owners.TryGetValue(id, out var list))
                    {
                        owners[id] = list = [];
                    }

                    list.Add(s.File);
                }
            }

            clashes.AddRange(owners.Where(kv => kv.Value.Count > 1)
                .Select(kv => $"{what} '{kv.Key}' is used by {string.Join(", ", kv.Value)}"));
        }
    }

    [Fact]
    public async Task All_scenario_files_pass_against_one_shared_app_instance()
    {
        var files = LoadAll();
        if (files.Count == 0)
        {
            return;
        }

        await using var factory = new ApiFactory();
        using var client = factory.CreateClient();

        foreach (var (file, root) in files)
        {
            foreach (var evt in root.GetProperty("events").EnumerateArray())
            {
                var response = await client.PostAsync("/events", new StringContent(evt.GetRawText(), Encoding.UTF8, "application/json"));
                Assert.True((int)response.StatusCode < 500, $"{file}: got {(int)response.StatusCode} for {evt.GetRawText()}");
            }
        }

        var failures = new List<string>();
        var races = 0;
        foreach (var (file, root) in files)
        {
            foreach (var race in root.GetProperty("expected").EnumerateObject())
            {
                races++;
                var response = await client.GetAsync($"/races/{Uri.EscapeDataString(race.Name)}/results");
                var body = await response.Content.ReadAsStringAsync();
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    failures.Add($"{file} race {race.Name}: HTTP {(int)response.StatusCode} {body}");
                    continue;
                }

                var expected = Normalize(race.Value);
                var actual = Normalize(JsonDocument.Parse(body).RootElement);
                if (!expected.SequenceEqual(actual))
                {
                    failures.Add($"{file} race {race.Name}:\n  expected {string.Join(", ", expected)}\n  actual   {string.Join(", ", actual)}");
                }
            }
        }

        Assert.True(races > 0, "scenario files contain no expected races");
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    private static ScenarioIds Collect(string file, JsonElement root)
    {
        var s = new ScenarioIds(file, new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        foreach (var evt in root.GetProperty("events").EnumerateArray())
        {
            Add(s.Timers, evt, "timer_id");
            Add(s.Rings, evt, "ring");
            Add(s.Rings, evt, "old_ring");
            Add(s.Rings, evt, "new_ring");
            Add(s.Races, evt, "race_id");
            if (evt.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in entries.EnumerateArray())
                {
                    Add(s.Rings, entry, "ring");
                    Add(s.Lofts, entry, "loft_id");
                }
            }

            if (evt.TryGetProperty("distances_m", out var distances) && distances.ValueKind == JsonValueKind.Object)
            {
                foreach (var loft in distances.EnumerateObject())
                {
                    s.Lofts.Add(loft.Name);
                }
            }
        }

        foreach (var race in root.GetProperty("expected").EnumerateObject())
        {
            s.Races.Add(race.Name);
        }

        return s;

        static void Add(HashSet<string> set, JsonElement element, string property)
        {
            if (element.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            {
                set.Add(value.ToString());
            }
        }
    }

    private static List<(string File, JsonElement Root)> LoadAll()
    {
        var dir = FindScenarioDir();
        if (dir is null)
        {
            return [];
        }

        return Directory.GetFiles(dir, "*.json")
            .Order(StringComparer.Ordinal)
            .Select(path =>
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                return (Path.GetFileName(path), doc.RootElement.Clone());
            })
            .ToList();
    }

    private static List<string> Normalize(JsonElement array) =>
        array.EnumerateArray()
            .Select(e => e.GetProperty("ring").GetString() + "="
                         + e.GetProperty("speed_m_per_min").GetDecimal().ToString("0.00", CultureInfo.InvariantCulture))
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
        }

        return null;
    }
}
