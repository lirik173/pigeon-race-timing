using PigeonClub.Domain;
using static PigeonClub.Domain.Tests.TestKit;

namespace PigeonClub.Domain.Tests;

/// <summary>
/// SPEC §4.0: <c>Compute</c> never throws for anything the store can hold. Arithmetic that leaves the range of
/// <see cref="DateTimeOffset"/> or <see cref="decimal"/> makes that arrival's time unknown or that loft's distance
/// missing, with a <c>VALUE_OUT_OF_RANGE</c> finding.
/// </summary>
public class TotalityTests
{
    private static readonly DateTimeOffset[] ExtremeTimes =
    [
        DateTimeOffset.MinValue,
        DateTimeOffset.MinValue.AddTicks(1),
        DateTimeOffset.MaxValue,
        DateTimeOffset.MaxValue.AddTicks(-1),
        Day("2000-01-01T00:00:00Z"),
        Release,
        Release.AddTicks(1),
        Release.AddTicks(-1),
        At("07:00:00"),
        At("07:30:00"),
    ];

    private static readonly decimal[] ExtremeDistances =
        [decimal.MaxValue, decimal.MinValue, 0m, 0.0000000000000000000000000001m, 1m, 60000m, 7.9e27m, -1m];

    private static readonly long[] ExtremeSeqs = [long.MinValue, long.MinValue + 1, -1, 0, 1, 2, 3, long.MaxValue - 1, long.MaxValue];

    [Fact]
    public void Rule_4_0_overflowing_corrected_time_makes_the_arrival_unknown_with_finding()
    {
        // Red-team P1: power_on at 0001, arrival at 9999, check that maps 0001 → 9999. Rev 1 answered 500 forever.
        var events = new[]
        {
            Pow("L1", 1, DateTimeOffset.MinValue),
            Arr("L1", 2, Day("9999-12-31T00:00:00Z"), "A"),
            Chk("L1", 3, Day("0001-01-01T00:00:01Z"), Day("9999-12-31T23:59:59Z")),
            Arr("L2", 1, At("07:00:00"), "B"),
        };

        var report = Compute(Race(), events);

        Assert.Equal([("B", 500m)], Results(report));
        Assert.Equal(EntryStatus.PendingClock, EntryOf(report, "A").Status);
        Assert.Null(EntryOf(report, "A").Pending[0].TrueTime);
        var f = Assert.Single(Findings(report, FindingCode.ValueOutOfRange));
        Assert.Equal("L1", f.TimerId);
        Assert.Equal([2L], f.Seqs);
    }

    [Fact]
    public void Rule_4_0_overflowing_corrected_time_below_the_minimum_is_unknown_too()
    {
        var events = new[]
        {
            Pow("L1", 1, DateTimeOffset.MaxValue),
            Arr("L1", 2, Day("0001-01-02T00:00:00Z"), "A"),
            Chk("L1", 3, Day("9999-12-31T00:00:00Z"), Day("0001-01-01T00:00:00Z")),
        };

        var report = Compute(Race(), events);

        Assert.Empty(report.Results);
        Assert.Contains(Findings(report, FindingCode.ValueOutOfRange), f => f.Seqs.SequenceEqual([2L]));
    }

    [Fact]
    public void Rule_4_0_speed_overflow_makes_the_loft_distance_missing_with_finding()
    {
        // Code review #2: distance 79228162514264337593543950335 * 60 overflows decimal.
        var race = Race(distances: new Dictionary<string, decimal> { ["L1"] = decimal.MaxValue, ["L2"] = 30000m });
        var report = Compute(race, [Arr("L1", 1, At("07:00:00"), "A"), Arr("L2", 1, At("07:00:00"), "B")]);

        Assert.Equal([("B", 500m)], Results(report));
        Assert.Equal(EntryStatus.NoDistance, EntryOf(report, "A").Status);
        var f = Assert.Single(Findings(report, FindingCode.ValueOutOfRange));
        Assert.Contains("L1", f.Message);
    }

    [Fact]
    public void Rule_4_0_a_100000_edge_ring_chain_in_the_worst_order_does_not_overflow_the_stack()
    {
        // Final review #1: edges R0100000→R0099999, …, R0000001→R0000000 sent in this order built a 100 000-deep
        // parent chain, and the recursive root lookup crashed the process.
        const int chainLength = 100_000;
        static string RingAt(int i) => $"R{i:D7}";
        var chain = Enumerable.Range(1, chainLength)
            .Reverse()
            .Select(i => new RingReplacement(RingAt(i), RingAt(i - 1)))
            .ToList();
        var race = Race(entries: [new Entry(RingAt(chainLength), "L1")]);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var report = Compute(race, [Arr("L1", 1, At("07:00:00"), RingAt(0))], chain);
        watch.Stop();

        Assert.Equal([(RingAt(chainLength), 1000m)], Results(report));
        Assert.Equal(RingAt(0), EntryOf(report, RingAt(chainLength)).Finish!.MatchedRing);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
    }

    [Fact]
    public void Rule_4_0_compute_is_total_over_extreme_timestamps_distances_and_seqs()
    {
        var rng = new Random(40);
        for (var run = 0; run < 2000; run++)
        {
            var race = new Race(
                "R1",
                Pick(rng, ExtremeTimes),
                [new Entry("A", "L1"), new Entry("B", "L2")],
                new Dictionary<string, decimal> { ["L1"] = Pick(rng, ExtremeDistances), ["L2"] = Pick(rng, ExtremeDistances) });

            var events = new List<TimerEvent>();
            for (var i = rng.Next(1, 9); i > 0; i--)
            {
                var timer = Pick(rng, new[] { "L1", "L2", "T9" });
                var seq = Pick(rng, ExtremeSeqs);
                var clock = Pick(rng, ExtremeTimes);
                events.Add(rng.Next(3) switch
                {
                    0 => Arr(timer, seq, clock, Pick(rng, new[] { "A", "B", "X" })),
                    1 => Pow(timer, seq, clock),
                    _ => Chk(timer, seq, clock, Pick(rng, ExtremeTimes)),
                });
            }

            var conflicts = new[] { new Conflict("timer", "L1#x", "L1", Pick(rng, ExtremeSeqs)) };
            var report = Compute(race, events, [new RingReplacement("A", "X")], conflicts);

            Assert.NotNull(Serialize(report));
            Assert.All(report.Results, r => Assert.Equal(Math.Round(r.SpeedMPerMin, 2), r.SpeedMPerMin));
        }
    }

    private static T Pick<T>(Random rng, IReadOnlyList<T> items) => items[rng.Next(items.Count)];
}
