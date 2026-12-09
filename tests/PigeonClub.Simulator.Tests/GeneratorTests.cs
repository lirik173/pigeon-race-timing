using System.Text.Json.Nodes;
using PigeonClub.Simulator;

namespace PigeonClub.Simulator.Tests;

public class GeneratorTests
{
    private const int N = 40;

    private static Scenario Gen(int seed, int races, out IReadOnlyList<RaceDay> days) =>
        Scenario.Generate(WorldConfig.ForVerify(seed), races, out days);

    [Fact]
    public void Same_seed_gives_same_bytes()
    {
        string a = Gen(42, 15, out _).ToJson();
        string b = Gen(42, 15, out _).ToJson();
        Assert.Equal(a, b);
        Assert.NotEqual(a, Gen(43, 15, out _).ToJson());
    }

    [Fact]
    public void Restart_replay_reproduces_later_races_exactly()
    {
        // what run mode does after a restart: fast-forward to the persisted index, continue
        var full = new Season(WorldConfig.ForVerify(9));
        var all = Enumerable.Range(0, 12).Select(_ => full.Next()).ToList();
        var resumed = new Season(WorldConfig.ForVerify(9));
        resumed.FastForward(7);
        for (int k = 7; k < 12; k++)
        {
            var d = resumed.Next();
            Assert.Equal(string.Join("\n", all[k].Events.Select(e => e.ToJsonString())), string.Join("\n", d.Events.Select(e => e.ToJsonString())));
            Assert.Equal(all[k].Expected, d.Expected);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(42)]
    [InlineData(2026)]
    public void Per_timer_seq_strictly_increases_and_true_time_increases_with_seq(int seed)
    {
        Gen(seed, N, out var days);
        foreach (var timer in days.SelectMany(d => d.Truth.TimerRecords).GroupBy(r => r.TimerId))
        {
            var recs = timer.ToList();   // in generation order = race by race
            for (int i = 1; i < recs.Count; i++)
            {
                Assert.True(recs[i].Seq == recs[i - 1].Seq + 1, $"{timer.Key}: seq {recs[i - 1].Seq} then {recs[i].Seq}");
                Assert.True(recs[i].TrueTime > recs[i - 1].TrueTime, $"{timer.Key}: true time not increasing at seq {recs[i].Seq}");
            }
        }
    }

    [Fact]
    public void Every_fault_type_occurs_within_N_races()
    {
        Gen(2026, N, out var days);
        var f = days.Select(d => d.Truth.Faults).ToList();
        Assert.True(f.Sum(x => x.Duplicates) > 0, "duplicates");
        Assert.True(f.Count(x => x.Shuffled) > 0, "shuffling");
        Assert.True(f.Count(x => x.SilentTimer is not null) > 0, "silent timer flushing at the end");
        Assert.True(f.Sum(x => x.Outages) > 0, "power outages");
        Assert.True(f.Sum(x => x.DoubleOutageTimers) > 0, "two outages on one timer in one day");
        Assert.True(f.Sum(x => x.FactoryResets) > 0, "clock factory reset");
        Assert.True(f.Sum(x => x.ChecksBeforeArrival) > 0, "check physically before an arrival of the same segment");
        Assert.True(f.Sum(x => x.IdleChecks) > 0, "check without outage");
        Assert.True(f.Sum(x => x.PreReleaseEntries) > 0, "pre-release entries");
        Assert.True(f.Sum(x => x.ReEntries) > 0, "re-entries");
        Assert.True(f.Sum(x => x.NotEnteredArrivals) > 0, "un-entered birds");
        Assert.True(f.Sum(x => x.ForeignLoftVisits) > 0, "foreign-loft visits");
        Assert.True(f.Sum(x => x.LostBirds) > 0, "birds that never arrive");
        Assert.True(f.Sum(x => x.ReplacementsInTime) > 0, "ring replacement reported in time");
        Assert.True(f.Sum(x => x.ReplacementsLate) > 0, "ring replacement reported late");
        Assert.True(f.Sum(x => x.ReplacementsNever) > 0, "ring replacement never reported");
        Assert.True(f.Sum(x => x.ReplacementChains) > 0, "ring replacement chains");
        Assert.True(f.Sum(x => x.RoundingTraps) > f.Sum(x => x.DecimalTraps), "exact x.xx5 speeds, binary-float family");
        Assert.True(f.Sum(x => x.DecimalTraps) > 0, "exact x.xx5 speeds that d/(s/60) in decimal misrounds");
        Assert.Equal(0, f.Sum(x => x.CheatedArrivals));   // verify scenarios are honest

        // and the faults have the consequences the brief requires
        var entries = days.SelectMany(d => d.Truth.Entries.Select(e => (d, e))).ToList();
        Assert.Contains(entries, x => !x.e.Lost && !x.e.RingLinkReported && x.d.Expected.All(r => r.Ring != x.e.EntryRing));
        Assert.Contains(entries, x => !x.e.Lost && x.e.EntryRing != x.e.WornRing && x.e.RingLinkReported && x.d.Expected.Any(r => r.Ring == x.e.EntryRing));
        Assert.Contains(entries, x => x.e.Lost && x.d.Expected.All(r => r.Ring != x.e.EntryRing));
        Assert.Contains(entries, x => x.e.FirstArrivalSegment > 0 && x.d.Expected.Any(r => r.Ring == x.e.EntryRing));
        // late reports are first sent after the first copy of every other event of the race (when no timer is held back)
        var lateDays = days.Where(d => d.Truth.Replacements.Any(r => r.Policy == ReportPolicy.Late) && d.Truth.Faults.SilentTimer is null).ToList();
        Assert.NotEmpty(lateDays);
        foreach (var d in lateDays)
        {
            var keys = d.Events.Select(e => e.ToJsonString()).ToList();
            int lastOtherFirstCopy = keys.Where((k, i) => (string?)d.Events[i]["type"] != "ring_replaced").Distinct().Max(k => keys.IndexOf(k));
            foreach (var late in d.Truth.Replacements.Where(r => r.Policy == ReportPolicy.Late))
                Assert.True(keys.IndexOf(Delivery.RingReplaced(late).ToJsonString()) > lastOtherFirstCopy);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(42)]
    [InlineData(2026)]
    public void Foreign_loft_visit_precedes_the_home_finish_and_expected_uses_the_home_arrival(int seed)
    {
        Gen(seed, N, out var days);
        int counted = 0;
        foreach (var d in days)
        {
            var visits = d.Truth.TimerRecords.Where(r => r.Cause == Cause.ForeignVisit).ToList();
            Assert.Equal(d.Truth.Faults.ForeignLoftVisits, visits.Count);
            foreach (var v in visits)
            {
                var entry = d.Truth.Entries.Single(e => e.WornRing == v.Ring);
                Assert.NotEqual(entry.LoftId, v.TimerId);                 // another loft's timer
                Assert.Equal(d.Truth.RaceId, v.RaceId);                   // recorded with the race id
                Assert.True(v.TrueTime > d.Truth.ReleaseAt, "visit after release");
                Assert.True(v.TrueTime < entry.FirstArrivalTrueTime, "visit before the home finish");
                if (!entry.RingLinkReported || !entry.ClockRecoverable) continue;
                long distance = d.Truth.DistancesM.Single(kv => kv.Key == entry.LoftId).Value;
                var expected = d.Expected.Single(r => r.Ring == entry.EntryRing).SpeedMPerMin;
                Assert.Equal(Speed.MetresPerMinute(distance, entry.FirstArrivalTrueTime!.Value - d.Truth.ReleaseAt), expected);
                Assert.True(Speed.MetresPerMinute(distance, v.TrueTime - d.Truth.ReleaseAt) > expected,
                    "counting the visit would publish a faster, wrong speed");
                counted++;
            }
        }
        Assert.True(counted > 0);
    }

    [Fact]
    public void Speeds_are_realistic_and_instants_whole_seconds()
    {
        var s = Gen(7, N, out _);
        Assert.All(s.Expected.SelectMany(r => r.Results), r => Assert.InRange(r.SpeedMPerMin, 800m, 1600m));
        foreach (var e in s.Events)
            foreach (var key in new[] { "clock", "true_time", "release_at" })
                if (e[key] is { } v) Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$", (string)v!);
    }

    [Fact]
    public void Ids_are_namespaced_by_seed_so_runs_never_collide()
    {
        var a = Gen(1, 3, out _);
        var b = Gen(2, 3, out _);
        static HashSet<string> Ids(Scenario s) => s.Events
            .SelectMany(e => new[] { e["race_id"], e["timer_id"], e["ring"], e["old_ring"], e["new_ring"] })
            .Where(n => n is not null).Select(n => (string)n!).ToHashSet();
        Assert.Empty(Ids(a).Intersect(Ids(b)));
    }

    [Fact]
    public void Scenario_file_round_trips()
    {
        var s = Gen(5, 4, out _);
        var back = Scenario.Parse(s.ToJson(), "x");
        Assert.Equal(s.ToJson(), back.ToJson());
        Assert.Equal(s.Expected.Count, back.Expected.Count);
    }

    [Fact]
    public void Live_cheating_falsifies_only_the_cheating_timers_clocks_and_keeps_truth()
    {
        const string cheater = "x-loft-02";
        var honest = new Season(WorldConfig.ForVerify(11) with { Namespace = "x" });
        var cheat = new Season(WorldConfig.ForVerify(11) with { Namespace = "x", Cheating = true, CheatLoft = 2 });
        int cheated = 0;
        for (int k = 0; k < 20; k++)
        {
            var h = honest.Next();
            var c = cheat.Next();
            Assert.Equal(h.Expected, c.Expected);   // truth unchanged
            Assert.Equal(h.Truth.TimerRecords.Where(r => r.TimerId != cheater), c.Truth.TimerRecords.Where(r => r.TimerId != cheater));

            var hc = h.Truth.TimerRecords.Where(r => r.TimerId == cheater).ToList();
            var cc = c.Truth.TimerRecords.Where(r => r.TimerId == cheater).ToList();
            Assert.Subset(cc.Select(r => r.TrueTime).ToHashSet(), hc.Select(r => r.TrueTime).ToHashSet());
            var added = cc.Where(r => !hc.Any(x => x.TrueTime == r.TrueTime)).ToList();
            Assert.All(added, r => Assert.Equal(Cause.JudgeCheck, r.Cause));   // only the judge's checks are added
            Assert.True(added.Count is 0 or 2);
            Assert.True(added.Count == 0 || c.Truth.Faults.CheatVariant!.StartsWith("set-back", StringComparison.Ordinal));
            Assert.All(c.Truth.TimerRecords.Where(r => r.Cheated), r => Assert.Equal(cheater, r.TimerId));
            cheated += c.Truth.Faults.CheatedArrivals;
        }
        Assert.True(cheated > 0);
    }

    [Theory]
    [InlineData(11, 2)]
    [InlineData(2026, 3)]
    [InlineData(42, 1)]
    public void Every_live_cheat_leaves_in_the_event_stream_the_evidence_an_audit_rule_keys_on(int seed, int cheatLoft)
    {
        var season = new Season(WorldConfig.ForVerify(seed) with { Namespace = "x", Cheating = true, CheatLoft = cheatLoft });
        string timer = $"x-loft-{cheatLoft:D2}";
        var sent = new Dictionary<long, JsonObject>();   // the cheating timer's events so far, first copy per seq
        int setBack = 0, rewound = 0;
        for (int k = 0; k < N; k++)
        {
            var day = season.Next();
            var today = new HashSet<long>();
            foreach (var e in day.Events.Where(e => (string?)e["timer_id"] == timer))
            {
                long seq = (long)e["seq"]!;
                sent.TryAdd(seq, e);
                today.Add(seq);
            }
            string? variant = day.Truth.Faults.CheatVariant;
            if (variant is null) continue;

            var (regression, contradiction) = AuditEvidence(sent.Values, today);
            if (variant.StartsWith("set-back", StringComparison.Ordinal))
            {
                setBack++;
                Assert.True(contradiction, $"{day.Truth.RaceId} {variant}: no check contradicting segment 0 or another check");
            }
            else
            {
                rewound++;
                Assert.True(regression, $"{day.Truth.RaceId} {variant}: no clock regression within a segment");
            }
        }
        int cheatDays = setBack + rewound;
        Assert.True(cheatDays >= N / 2, $"only {cheatDays} cheat days in {N}");
        Assert.True(setBack * 4 >= cheatDays && rewound * 4 >= cheatDays, $"set-back {setBack}, rewound {rewound}: both variants must be common");
    }

    /// <summary>
    /// Reads one timer's events as the audit rules of SPEC §5 do (segments from power_on by seq) and reports whether
    /// an event sent today takes part in (a) a raw clock decrease within a segment (CLOCK_REGRESSION) or (b) a check
    /// whose offset is non-zero in segment 0 (PRE_OUTAGE_DEVIATION) or differs by more than 1 s from another check
    /// of its segment (CHECK_MISMATCH).
    /// </summary>
    private static (bool ClockRegression, bool CheckContradiction) AuditEvidence(IEnumerable<JsonObject> timerEvents, IReadOnlySet<long> today)
    {
        var rows = new List<(long Seq, int Segment, string Type, long Clock, long? TrueTime)>();
        int segment = 0;
        foreach (var e in timerEvents.OrderBy(e => (long)e["seq"]!))
        {
            string type = (string)e["type"]!;
            if (type == "power_on") segment++;
            long? trueTime = e["true_time"] is { } t ? Iso.Parse((string)t!) : null;
            rows.Add(((long)e["seq"]!, segment, type, Iso.Parse((string)e["clock"]!), trueTime));
        }
        bool regression = rows.Zip(rows.Skip(1)).Any(p =>
            p.First.Segment == p.Second.Segment && p.Second.Clock < p.First.Clock && today.Contains(p.Second.Seq));
        var checks = rows.Where(r => r.Type == "clock_check").Select(r => (r.Seq, r.Segment, Offset: r.TrueTime!.Value - r.Clock)).ToList();
        bool contradiction = checks.Where(c => today.Contains(c.Seq)).Any(c =>
            (c.Segment == 0 && c.Offset != 0) ||
            checks.Any(o => o.Segment == c.Segment && Math.Abs(o.Offset - c.Offset) > 1));
        return (regression, contradiction);
    }
}
