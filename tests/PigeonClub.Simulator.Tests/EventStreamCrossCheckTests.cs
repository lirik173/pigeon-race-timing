using System.Text.Json.Nodes;
using PigeonClub.Simulator;

namespace PigeonClub.Simulator.Tests;

/// <summary>
/// Cross-check, test code only: read the generated EVENT STREAM the way a careful club secretary would read the
/// protocol in SPEC §3–§4, and confirm it yields exactly the oracle's truth-derived expectations. If the events and the
/// truth ever drift apart (wrong clock, wrong seq, ring chain not sent), this fails. Production code never does this.
/// </summary>
public class EventStreamCrossCheckTests
{
    private static Dictionary<string, List<ExpectedResult>> ReadFromEvents(IEnumerable<JsonObject> raw)
    {
        // dedupe: first copy wins (generated duplicates are byte-identical anyway)
        var seen = new HashSet<string>();
        var events = new List<JsonObject>();
        foreach (var e in raw)
        {
            string type = (string)e["type"]!;
            string key = type switch
            {
                "race" => "race|" + (string)e["race_id"]!,
                "ring_replaced" => $"ring|{e["old_ring"]}|{e["new_ring"]}",
                _ => $"timer|{e["timer_id"]}|{e["seq"]}",
            };
            if (seen.Add(key)) events.Add(e);
            else Assert.Equal(events.First(x => KeyOf(x) == key).ToJsonString(), e.ToJsonString());
        }

        // ring identity: union-find over ring_replaced
        var parent = new Dictionary<string, string>();
        string Find(string r) { while (parent.TryGetValue(r, out var p) && p != r) r = p; return r; }
        foreach (var e in events.Where(e => (string)e["type"]! == "ring_replaced"))
        {
            string a = Find((string)e["old_ring"]!), b = Find((string)e["new_ring"]!);
            if (a != b) parent[a] = b;
        }

        // true time of every arrival: offset from a check in the same segment
        var trueTimeOf = new Dictionary<JsonObject, long?>();
        foreach (var timer in events.Where(e => e["timer_id"] is not null).GroupBy(e => (string)e["timer_id"]!))
        {
            var ordered = timer.OrderBy(e => (long)e["seq"]!).ToList();
            int seg = 0;
            var segOf = new Dictionary<JsonObject, int>();
            foreach (var e in ordered)
            {
                if ((string)e["type"]! == "power_on") seg++;
                segOf[e] = seg;
            }
            var offsets = ordered.Where(e => (string)e["type"]! == "clock_check")
                .GroupBy(e => segOf[e])
                .ToDictionary(g => g.Key, g =>
                {
                    var offs = g.Select(c => Iso.Parse((string)c["true_time"]!) - Iso.Parse((string)c["clock"]!)).Distinct().ToList();
                    Assert.Single(offs);   // honest timers: one offset per segment
                    return offs[0];
                });
            foreach (var e in ordered.Where(e => (string)e["type"]! == "arrival"))
            {
                int s = segOf[e];
                long? off = offsets.TryGetValue(s, out var o) ? o : s == 0 ? 0 : null;
                if (s == 0) Assert.True(off == 0, "segment 0 clock must be right");
                trueTimeOf[e] = off is null ? null : Iso.Parse((string)e["clock"]!) + off;
            }
        }

        var result = new Dictionary<string, List<ExpectedResult>>();
        foreach (var race in events.Where(e => (string)e["type"]! == "race"))
        {
            string id = (string)race["race_id"]!;
            long release = Iso.Parse((string)race["release_at"]!);
            var dist = (JsonObject)race["distances_m"]!;
            var rows = new List<(string Ring, decimal Exact, decimal Rounded)>();
            foreach (var entry in ((JsonArray)race["entries"]!).Cast<JsonObject>())
            {
                string ring = (string)entry["ring"]!, loft = (string)entry["loft_id"]!;
                var finish = events
                    .Where(e => (string)e["type"]! == "arrival" && (string?)e["race_id"] == id && (string?)e["timer_id"] == loft)
                    .Where(e => Find((string)e["ring"]!) == Find(ring))
                    .Select(e => trueTimeOf[e])
                    .Where(t => t is not null && t > release)
                    .Min();
                if (finish is null) continue;
                decimal d = Scenario.ReadDecimal(dist[loft]!);
                decimal exact = d * 60m / (finish.Value - release);
                rows.Add((ring, exact, Math.Round(exact, 2, MidpointRounding.AwayFromZero)));
            }
            result[id] = rows.OrderByDescending(r => r.Exact).ThenBy(r => r.Ring, StringComparer.Ordinal)
                .Select(r => new ExpectedResult(r.Ring, r.Rounded)).ToList();
        }
        return result;

        static string KeyOf(JsonObject e) => (string)e["type"]! switch
        {
            "race" => "race|" + (string)e["race_id"]!,
            "ring_replaced" => $"ring|{e["old_ring"]}|{e["new_ring"]}",
            _ => $"timer|{e["timer_id"]}|{e["seq"]}",
        };
    }

    [Theory]
    [InlineData(1)]
    [InlineData(42)]
    [InlineData(2026)]
    public void Events_encode_exactly_the_truth(int seed)
    {
        var s = Scenario.Generate(WorldConfig.ForVerify(seed), 40, out _);
        var fromEvents = ReadFromEvents(s.Events);
        foreach (var race in s.Expected)
            Assert.Equal(race.Results.ToList(), fromEvents[race.RaceId]);
    }

    [Theory]
    [InlineData(3, 1)]
    [InlineData(3, 2)]
    [InlineData(77, 5)]
    public void Chaos_keeps_every_event_and_the_same_answers(int seed, int chaosSeed)
    {
        var s = Scenario.Generate(WorldConfig.ForVerify(seed), 25, out _);
        var chaotic = Chaos.Apply(s.Events, chaosSeed);
        Assert.NotEqual(s.Events.Select(e => e.ToJsonString()), chaotic.Select(e => e.ToJsonString()));
        var distinctBefore = s.Events.Select(e => e.ToJsonString()).ToHashSet();
        var distinctAfter = chaotic.Select(e => e.ToJsonString()).ToHashSet();
        Assert.True(distinctBefore.SetEquals(distinctAfter));
        Assert.True(chaotic.Count > s.Events.Count);   // duplicates were added
        var fromEvents = ReadFromEvents(chaotic);
        foreach (var race in s.Expected)
            Assert.Equal(race.Results.ToList(), fromEvents[race.RaceId]);
    }

    [Fact]
    public void Chaos_flushes_one_timer_at_the_end()
    {
        var s = Scenario.Generate(WorldConfig.ForVerify(4), 5, out _);
        var chaotic = Chaos.Apply(s.Events, 9);
        string? last = (string?)chaotic[^1]["timer_id"];
        Assert.NotNull(last);
        int firstOfLast = chaotic.FindIndex(e => (string?)e["timer_id"] == last);
        Assert.All(chaotic.Skip(firstOfLast), e => Assert.Equal(last, (string?)e["timer_id"]));
    }
}
