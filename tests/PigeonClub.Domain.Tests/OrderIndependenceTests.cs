using PigeonClub.Domain;
using static PigeonClub.Domain.Tests.TestKit;

namespace PigeonClub.Domain.Tests;

/// <summary>
/// Property-style: events arrive duplicated and in arbitrary order (docs/TASK.md facts), so any permutation and
/// any duplication of the inputs must give an identical report — results, audit and findings.
/// </summary>
public class OrderIndependenceTests
{
    private static readonly DateTimeOffset Reset = Day("2000-01-01T00:00:00Z");

    private static Race RichRace() => Race(
        entries:
        [
            new Entry("A", "L1"), new Entry("B", "L2"), new Entry("C", "L3"), new Entry("D", "L1"), new Entry("E", "L4"),
        ],
        distances: new Dictionary<string, decimal>
        {
            ["L1"] = 61234.5m,
            ["L2"] = 48000m,
            ["L3"] = 75500.25m,
            ["L4"] = 52000m,
        });

    private static List<TimerEvent> RichEvents() =>
    [
        // L1: honest, pre-release visit, finish, re-entry, a foreign bird, an unentered bird.
        Arr("L1", 1, At("05:40:00"), "A"),
        Arr("L1", 2, At("07:01:02.250"), "A"),
        Arr("L1", 3, At("07:03:00"), "D"),
        Arr("L1", 4, At("07:05:00"), "A"),
        Arr("L1", 5, At("07:06:00"), "B"), // foreign loft
        Arr("L1", 6, At("07:07:00"), "STRAY"),

        // L2: outage before the bird comes home, check later.
        Arr("L2", 10, At("05:55:00"), "B"),
        Pow("L2", 11, Reset),
        Arr("L2", 12, Reset.AddMinutes(52).AddSeconds(17), "B"), // outage at 06:10 → true 07:02:17
        Chk("L2", 13, Reset.AddHours(3), At("09:10:00")),

        // L3: bird arrives wearing a replacement ring; two outages; check only in the 2nd segment.
        Pow("L3", 1, Reset),
        Chk("L3", 2, Reset.AddMinutes(5), At("06:35:00")),
        Arr("L3", 3, Reset.AddMinutes(50), "C-NEW"),
        Pow("L3", 4, Reset),
        Arr("L3", 5, Reset.AddMinutes(10), "C-NEW"), // re-entry with unknown clock
        Chk("L3", 6, Reset.AddMinutes(20), At("08:00:00")),

        // L4: outage, no check yet → pending.
        Pow("L4", 1, Reset),
        Arr("L4", 2, Reset.AddMinutes(40), "E"),

        // other race on the same timer
        Arr("L1", 7, At("09:00:00"), "A", race: "R0"),
    ];

    private static List<RingReplacement> RichReplacements() =>
    [
        new RingReplacement("C", "C-MID"),
        new RingReplacement("C-MID", "C-NEW"),
        new RingReplacement("UNRELATED", "UNRELATED-2"),
    ];

    private static List<Conflict> RichConflicts() =>
    [
        new Conflict("timer", "L1#2", "L1", 2),
        new Conflict("timer", "L1#2", "L1", 2),
        new Conflict("race", "R1", RaceId: "R1"),
    ];

    [Fact]
    public void Rich_scenario_has_expected_results()
    {
        var report = Compute(RichRace(), RichEvents(), RichReplacements(), RichConflicts());

        // A: 61234.5 m / 3662.25 s; D: 61234.5 m / 3780 s; B: 48000 m / 3737 s (after outage);
        // C: 75500.25 m / 4800 s (arrived as C-NEW, chain C → C-MID → C-NEW).
        Assert.Equal(
            [("A", 1003.23m), ("D", 971.98m), ("C", 943.75m), ("B", 770.67m)],
            Results(report));
        Assert.Equal(EntryStatus.PendingClock, EntryOf(report, "E").Status);
        Assert.Equal("C-NEW", EntryOf(report, "C").Finish!.MatchedRing);
        Assert.Equal(IgnoreReason.ReEntry, Ignored(report, "L3", 5));
        Assert.Equal(IgnoreReason.ForeignLoft, Ignored(report, "L1", 5));
        Assert.Equal(IgnoreReason.NotEntered, Ignored(report, "L1", 6));
        Assert.Equal(IgnoreReason.BeforeRelease, Ignored(report, "L2", 10));
    }

    [Fact]
    public void Any_permutation_and_duplication_gives_identical_report()
    {
        var baseline = Serialize(Compute(RichRace(), RichEvents(), RichReplacements(), RichConflicts()));
        var rng = new Random(20260601);

        for (var i = 0; i < 300; i++)
        {
            var events = Shuffle(Duplicate(RichEvents(), rng), rng);
            var replacements = Shuffle(Duplicate(RichReplacements(), rng), rng)
                .Select(r => rng.Next(2) == 0 ? r : new RingReplacement(r.NewRing, r.OldRing))
                .ToList();
            var conflicts = Shuffle(Duplicate(RichConflicts(), rng), rng);

            var actual = Serialize(Compute(RichRace(), events, replacements, conflicts));
            Assert.Equal(baseline, actual);
        }
    }

    private static List<T> Duplicate<T>(List<T> items, Random rng)
    {
        var copy = new List<T>(items);
        foreach (var item in items)
        {
            for (var k = rng.Next(3); k > 0; k--)
            {
                copy.Add(item);
            }
        }

        return copy;
    }

    private static List<T> Shuffle<T>(List<T> items, Random rng)
    {
        var copy = new List<T>(items);
        for (var i = copy.Count - 1; i > 0; i--)
        {
            var j = rng.Next(i + 1);
            (copy[i], copy[j]) = (copy[j], copy[i]);
        }

        return copy;
    }
}
