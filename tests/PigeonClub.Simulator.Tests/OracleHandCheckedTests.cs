using PigeonClub.Simulator;

namespace PigeonClub.Simulator.Tests;

/// <summary>
/// The oracle itself is tested against numbers worked out by hand from the generated events
/// (lofts=2, birds/loft=2, one race). Working is in the comments; every division was done long-hand.
/// </summary>
public class OracleHandCheckedTests
{
    private static RaceDay Tiny(int seed) => new Season(WorldConfig.ForVerify(seed, lofts: 2, birdsPerLoft: 2)).Next();

    private static void AssertResults(RaceDay day, params (string Ring, decimal Speed)[] expected) =>
        Assert.Equal(expected.Select(e => new ExpectedResult(e.Ring, e.Speed)).ToList(), day.Expected.ToList());

    [Fact]
    public void Seed1_outage_before_finishes_clock_corrected_from_later_check()
    {
        // release 2026-05-02T07:54:23Z; distances loft-01 124395, loft-02 122364.
        // loft-02: seq1 power_on clock 12:34:00 (segment 1); seq6 clock_check clock 19:16:34 true 16:23:39
        //   → offset = 16:23:39 − 19:16:34 = −2:52:55.
        //   0003 seq2 clock 12:37:15 → true 09:44:20 → 1:49:57 = 6597 s → 60·122364/6597 = 7341840/6597 = 1112.9059… → 1112.91
        //   0004 seq3 clock 12:45:18 → true 09:52:23 → 1:58:00 = 7080 s → 7341840/7080 = 1036.9830… → 1036.98 (seq4, seq5 are re-entries)
        // loft-01 (no outage, segment 0):
        //   0001 seq1 09:36:21 → 1:41:58 = 6118 s → 60·124395/6118 = 7463700/6118 = 1219.9575… → 1219.96
        //   0002 seq2 10:13:32 → 2:19:09 = 8349 s → 7463700/8349 = 893.9633… → 893.96
        var day = Tiny(1);
        Assert.Equal("2026-05-02T07:54:23Z", Iso.Format(day.Truth.ReleaseAt));
        Assert.Contains(day.Events, e => (string?)e["type"] == "power_on" && (string?)e["timer_id"] == "g1-loft-02" && (long)e["seq"]! == 1
                                         && (string?)e["clock"] == "2026-05-02T12:34:00Z");
        Assert.Contains(day.Events, e => (string?)e["type"] == "clock_check" && (string?)e["clock"] == "2026-05-02T19:16:34Z"
                                         && (string?)e["true_time"] == "2026-05-02T16:23:39Z");
        AssertResults(day, ("UA-g1-0001", 1219.96m), ("UA-g1-0003", 1112.91m), ("UA-g1-0004", 1036.98m), ("UA-g1-0002", 893.96m));
    }

    [Fact]
    public void Seed2_factory_reset_two_outages_midpoint_late_ring_replacement_and_foreign_loft_visit()
    {
        // release 2026-05-02T07:57:00Z; distances loft-01 92391, loft-02 113309. The check loft-02 seq4 is sent twice.
        // loft-01: seq1 power_on clock 2000-01-01T00:00:00 (factory reset); seq5 check clock 2000-01-01T12:39:09, true 2026-05-02T19:55:58
        //   → true = clock + (19:55:58 − 12:39:09 on the 2000-01-01 → 2026-05-02 date shift).
        //   Entry UA-g2-0002 wears UA-g2-0005 (ring_replaced 0002→0005 is sent after all timer events: late → still counts).
        //   0005 seq2 clock 2000-01-01T01:46:51 → true = 19:55:58 − (12:39:09 − 01:46:51) = 19:55:58 − 10:52:18 = 09:03:40
        //   → 1:06:40 = 4000 s → 60·92391/4000 = 5543460/4000 = 1385.865 exactly → 1385.87 (midpoint, away from zero)
        //   Foreign visit: seq3 is UA-g2-0004 (a loft-02 bird) with race id g2-race-0001, clock 2000-01-01T02:15:26
        //   → true = 19:55:58 − (12:39:09 − 02:15:26) = 19:55:58 − 10:23:43 = 09:32:15 → 1:35:15 = 5715 s after release.
        //   Counted as a finish it would give 6798540/5715 = 1189.59… (5715·1189 = 6795135, rem 3405) → 1189.60: wrong,
        //   SPEC §4.3 — loft-02 has a timer, so only its arrivals count for 0004.
        // loft-02: seq1 power_on clock 06:32:31 (segment 1); seq4 check clock 07:51:14 true 10:04:46 → offset +2:13:32;
        //   seq6 second power_on (segment 2) with its own check seq7 — irrelevant to the finishes.
        //   0003 seq2 clock 07:26:33 → true 09:40:05 → 1:43:05 = 6185 s → 6798540/6185 = 1099.1980… → 1099.20
        //   0004 seq3 clock 07:42:36 → true 09:56:08 → 1:59:08 = 7148 s → 6798540/7148 = 951.1108… → 951.11
        //        (7148·951 = 6797748, remainder 792); seq5 is its re-entry. 09:32:15 (foreign) < 09:56:08 (home).
        //   Read naively (no correction) both loft-02 clocks are BEFORE release.
        var day = Tiny(2);
        Assert.Equal(1, day.Truth.Faults.RoundingTraps);
        Assert.Equal(1, day.Truth.Faults.ForeignLoftVisits);
        Assert.Equal(2, day.Events.Count(e => (string?)e["type"] == "clock_check" && (string?)e["timer_id"] == "g2-loft-02" && (long)e["seq"]! == 4));
        Assert.Contains(day.Events, e => (string?)e["clock"] == "2000-01-01T00:00:00Z");
        Assert.Contains(day.Events, e => (string?)e["type"] == "arrival" && (string?)e["timer_id"] == "g2-loft-01" && (long)e["seq"]! == 3
                                         && (string?)e["ring"] == "UA-g2-0004" && (string?)e["race_id"] == "g2-race-0001"
                                         && (string?)e["clock"] == "2000-01-01T02:15:26Z");
        Assert.Contains(day.Events, e => (string?)e["type"] == "clock_check" && (string?)e["timer_id"] == "g2-loft-01" && (long)e["seq"]! == 5
                                         && (string?)e["clock"] == "2000-01-01T12:39:09Z" && (string?)e["true_time"] == "2026-05-02T19:55:58Z");
        Assert.Equal(1189.60m, Speed.MetresPerMinute(113309, 5715));   // what counting the visit would publish
        AssertResults(day, ("UA-g2-0002", 1385.87m), ("UA-g2-0003", 1099.20m), ("UA-g2-0004", 951.11m));
    }

    [Fact]
    public void Seed3_never_reported_ring_is_absent()
    {
        // release 07:02:29; distances loft-01 214416, loft-02 216524.
        //   0001 (loft-01) arrivals seq1 09:23:12, seq2 10:44:48, seq3 11:20:33; a segment-0 check at seq7 shows offset 0
        //        → first = 09:23:12 → 2:20:43 = 8443 s → 60·214416/8443 = 12864960/8443 = 1523.7427… → 1523.74
        //   0003 (loft-02) seq1 09:37:29 → 2:35:00 = 9300 s → 12991440/9300 = 1396.9290… → 1396.93
        //   0004 (loft-02) wears UA-g3-0005; the replacement is never reported → the app cannot know → absent.
        //   0002 is not entered; its visits 16:31, 16:42 (sent twice), 17:48 are ignored.
        var day = Tiny(3);
        Assert.DoesNotContain(day.Events, e => (string?)e["type"] == "ring_replaced");
        Assert.Contains(day.Events, e => (string?)e["ring"] == "UA-g3-0005");
        AssertResults(day, ("UA-g3-0001", 1523.74m), ("UA-g3-0003", 1396.93m));
    }

    [Theory]
    // (distance, seconds, expected) — each checked by hand
    [InlineData(100000, 5000, "1200.00")]  // 6e6/5000 = 1200
    [InlineData(150000, 7777, "1157.26")]  // 9e6/7777 = 1157.2585… (7777·1157 = 8997989, rem 2011)
    [InlineData(80001, 4000, "1200.02")]   // 4800060/4000 = 1200.015 exactly → away from zero
    [InlineData(128008, 6400, "1200.08")]  // 7680480/6400 = 1200.075 exactly → away from zero
    [InlineData(1, 120, "0.50")]           // 60/120 = 0.5
    [InlineData(1, 24000, "0.00")]         // 0.0025 → 0.00
    [InlineData(1, 12000, "0.01")]         // 0.005 exactly → 0.01
    public void Speed_is_exact_and_rounds_midpoint_away_from_zero(long d, long s, string expected) =>
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), Speed.MetresPerMinute(d, s));

    [Fact]
    public void Literal_spec_formula_in_decimal_misrounds_some_exact_midpoints()
    {
        // Documents a SPEC §4.5 hazard. 60·102517/4960 = 6151020/4960: 4960·1240 = 6150400, remainder 620,
        // 620/4960 = 0.125 → exactly 1240.125 → 1240.13. But d / (s/60) in System.Decimal: 4960/60 = 82.666…67
        // (rounded up in the last digit), the quotient becomes 1240.1249999…9 and rounds DOWN to 1240.12.
        decimal literal = Math.Round(102517m / (4960m / 60m), 2, MidpointRounding.AwayFromZero);
        decimal safe = Math.Round(102517m * 60m / 4960m, 2, MidpointRounding.AwayFromZero);
        Assert.Equal(1240.12m, literal);
        Assert.Equal(1240.13m, safe);
        Assert.Equal(1240.13m, Speed.MetresPerMinute(102517, 4960));
    }

    [Fact]
    public void Every_decimal_trap_pair_is_a_midpoint_that_the_literal_formula_misrounds()
    {
        for (int j = 0; j < 414; j++)
        {
            long d = 102_517 + 62L * j;
            Assert.Equal(2480, 6000 * d % 4960);   // speed·100 = 6000·d/s has remainder exactly s/2 → a true midpoint
            decimal literal = Math.Round(d / (4960m / 60m), 2, MidpointRounding.AwayFromZero);
            Assert.NotEqual(Speed.MetresPerMinute(d, 4960), literal);
        }
    }

    [Fact]
    public void Ties_are_sorted_by_ring_ordinal()
    {
        var entries = new[]
        {
            new EntryTruth("UA-b", "UA-b", "L1", "b", false, 1000 + 6000, 0, true, true),
            new EntryTruth("UA-a", "UA-a", "L1", "a", false, 1000 + 6000, 0, true, true),
            new EntryTruth("UA-c", "UA-c", "L2", "c", false, 1000 + 3000, 0, true, true),   // same speed as a/b: 60000/3000 vs 120000/6000
        };
        var race = new RaceTruth(0, "R", 1000, [new("L1", 120000), new("L2", 60000)], entries, [], [], new FaultLog());
        Assert.Equal(["UA-a", "UA-b", "UA-c"], Oracle.Expected(race).Select(r => r.Ring).ToArray());
        Assert.All(Oracle.Expected(race), r => Assert.Equal(1200m, r.SpeedMPerMin));
    }
}
