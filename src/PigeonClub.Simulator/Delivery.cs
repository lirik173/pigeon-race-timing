using System.Text.Json.Nodes;

namespace PigeonClub.Simulator;

/// <summary>Turns truth into protocol events (TASK.md protocol) and applies delivery faults.</summary>
public static class Delivery
{
    public static JsonObject RaceEvent(RaceTruth r, IReadOnlyList<(string Ring, string LoftId)> entries)
    {
        var e = new JsonArray();
        foreach (var (ring, loft) in entries) e.Add(new JsonObject { ["ring"] = ring, ["loft_id"] = loft });
        var d = new JsonObject();
        foreach (var kv in r.DistancesM) d[kv.Key] = kv.Value;
        return new JsonObject
        {
            ["type"] = "race",
            ["race_id"] = r.RaceId,
            ["release_at"] = Iso.Format(r.ReleaseAt),
            ["entries"] = e,
            ["distances_m"] = d,
        };
    }

    public static JsonObject TimerEvent(TimerRecord t) => t.Kind switch
    {
        TimerEventKind.Arrival => new JsonObject
        {
            ["type"] = "arrival", ["timer_id"] = t.TimerId, ["seq"] = t.Seq,
            ["race_id"] = t.RaceId, ["ring"] = t.Ring, ["clock"] = Iso.Format(t.Clock),
        },
        TimerEventKind.PowerOn => new JsonObject
        {
            ["type"] = "power_on", ["timer_id"] = t.TimerId, ["seq"] = t.Seq, ["clock"] = Iso.Format(t.Clock),
        },
        _ => new JsonObject
        {
            ["type"] = "clock_check", ["timer_id"] = t.TimerId, ["seq"] = t.Seq,
            ["clock"] = Iso.Format(t.Clock), ["true_time"] = Iso.Format(t.TrueTime),
        },
    };

    public static JsonObject RingReplaced(RingReplacementTruth r) =>
        new() { ["type"] = "ring_replaced", ["old_ring"] = r.OldRing, ["new_ring"] = r.NewRing };

    /// <summary>
    /// Send order for one race: in-time ring reports, race, timer events in true-time order, late ring reports;
    /// never-reported replacements are not sent at all. Then, from the race's own rng:
    /// shuffle (late reports stay late), one timer goes silent and flushes at the end, duplicates (retries).
    /// </summary>
    public static List<JsonObject> ForRace(RaceTruth r, IReadOnlyList<(string Ring, string LoftId)> entries, Rng rng)
    {
        var f = r.Faults;
        var head = new List<JsonObject>();
        head.AddRange(r.Replacements.Where(x => x.Policy == ReportPolicy.InTime).Select(RingReplaced));
        head.Add(RaceEvent(r, entries));
        head.AddRange(r.TimerRecords.OrderBy(t => t.TrueTime).ThenBy(t => t.TimerId, StringComparer.Ordinal)
            .Select(TimerEvent));
        var late = r.Replacements.Where(x => x.Policy == ReportPolicy.Late).Select(RingReplaced).ToList();

        if (rng.Chance(70)) { rng.Shuffle(head); f.Shuffled = true; }
        var list = head.Concat(late).ToList();

        var timers = r.TimerRecords.Select(t => t.TimerId).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (timers.Count > 0 && rng.Chance(40))
        {
            string silent = rng.Pick(timers);
            f.SilentTimer = silent;
            var held = list.Where(e => (string?)e["timer_id"] == silent).ToList();
            list = list.Where(e => (string?)e["timer_id"] != silent).Concat(held).ToList();
        }

        foreach (var e in list.ToList())
        {
            if (!rng.Chance(8)) continue;
            int pos = list.IndexOf(e);
            list.Insert(rng.Next(pos + 1, list.Count + 1), (JsonObject)e.DeepClone());
            f.Duplicates++;
        }
        return list;
    }
}

/// <summary>
/// Extra delivery chaos for verify mode, on top of any scenario: global shuffle, ~10% duplicates,
/// and one timer's events held back and flushed at the very end. Never drops an event, so results must not change.
/// </summary>
public static class Chaos
{
    public static List<JsonObject> Apply(IReadOnlyList<JsonObject> events, int seed)
    {
        var rng = Rng.Create(seed, -2, 7);
        var list = events.Select(e => (JsonObject)e.DeepClone()).ToList();
        rng.Shuffle(list);
        foreach (var e in list.ToList())
        {
            if (!rng.Chance(10)) continue;
            int pos = list.IndexOf(e);
            list.Insert(rng.Next(pos + 1, list.Count + 1), (JsonObject)e.DeepClone());
        }
        var timers = list.Select(e => e["timer_id"]?.ToString()).Where(t => t is not null).Distinct()
            .OrderBy(t => t, StringComparer.Ordinal).ToList();
        if (timers.Count > 0)
        {
            string silent = rng.Pick(timers)!;
            var held = list.Where(e => e["timer_id"]?.ToString() == silent).ToList();
            list = list.Where(e => e["timer_id"]?.ToString() != silent).Concat(held).ToList();
        }
        return list;
    }
}
