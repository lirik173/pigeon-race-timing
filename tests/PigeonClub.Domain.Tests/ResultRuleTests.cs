using PigeonClub.Domain;
using static PigeonClub.Domain.Tests.TestKit;

namespace PigeonClub.Domain.Tests;

/// <summary>SPEC §4.2 – §4.5.</summary>
public class ResultRuleTests
{
    // ---------- 4.2 bird identity ----------

    [Fact]
    public void Rule_4_2_arrival_with_exact_entry_ring_is_attributed()
    {
        var report = Compute(Race(), [Arr("L1", 1, At("07:00:00"), "A")]);
        Assert.Equal([("A", 1000m)], Results(report));
        Assert.Null(EntryOf(report, "A").Finish!.MatchedRing);
    }

    [Fact]
    public void Rule_4_2_arrival_with_replacement_ring_is_reported_under_the_entry_ring()
    {
        var report = Compute(
            Race(),
            [Arr("L1", 1, At("07:00:00"), "A2")],
            [new RingReplacement("A", "A2")]);

        Assert.Equal([("A", 1000m)], Results(report));
        Assert.Equal("A2", EntryOf(report, "A").Finish!.MatchedRing);
    }

    [Fact]
    public void Rule_4_2_entry_made_with_new_ring_matches_arrival_with_old_ring()
    {
        // Undirected: direction and time of the replacement do not matter.
        var report = Compute(
            Race(entries: [new Entry("A2", "L1")]),
            [Arr("L1", 1, At("07:00:00"), "A")],
            [new RingReplacement("A", "A2")]);

        Assert.Equal([("A2", 1000m)], Results(report));
    }

    [Fact]
    public void Rule_4_2_replacement_chains_form_one_bird()
    {
        var report = Compute(
            Race(),
            [Arr("L1", 1, At("07:00:00"), "A3")],
            [new RingReplacement("A2", "A3"), new RingReplacement("A", "A2")]);

        Assert.Equal([("A", 1000m)], Results(report));
    }

    [Fact]
    public void Rule_4_2_exact_match_wins_over_component_match()
    {
        // A and A2 are the same component (both entered, oddly); an arrival with A2 goes to entry A2.
        var race = Race(
            entries: [new Entry("A", "L1"), new Entry("A2", "L1")],
            distances: new Dictionary<string, decimal> { ["L1"] = 60000m });
        var report = Compute(race, [Arr("L1", 1, At("07:00:00"), "A2")], [new RingReplacement("A", "A2")]);

        Assert.Equal([("A2", 1000m)], Results(report));
        Assert.Equal(EntryStatus.NotArrived, EntryOf(report, "A").Status);
    }

    [Fact]
    public void Rule_4_2_ambiguous_component_is_ignored_with_finding()
    {
        var race = Race(
            entries: [new Entry("A", "L1"), new Entry("A2", "L1")],
            distances: new Dictionary<string, decimal> { ["L1"] = 60000m });
        var report = Compute(
            race,
            [Arr("L1", 1, At("07:00:00"), "A3")],
            [new RingReplacement("A", "A2"), new RingReplacement("A2", "A3")]);

        Assert.Empty(report.Results);
        Assert.Equal(IgnoreReason.AmbiguousRing, Ignored(report, "L1", 1));
        Assert.Single(Findings(report, FindingCode.AmbiguousRing));
    }

    [Fact]
    public void Rule_4_2_unknown_ring_is_not_entered()
    {
        var report = Compute(Race(), [Arr("L1", 1, At("07:00:00"), "Z")]);
        Assert.Empty(report.Results);
        Assert.Equal(IgnoreReason.NotEntered, Ignored(report, "L1", 1));
    }

    [Fact]
    public void Rule_4_2_replacement_of_an_unrelated_ring_does_not_attribute()
    {
        var report = Compute(Race(), [Arr("L1", 1, At("07:00:00"), "Z")], [new RingReplacement("Y", "Z")]);
        Assert.Empty(report.Results);
    }

    // ---------- 4.3 home loft ----------

    [Fact]
    public void Rule_4_3_arrival_at_foreign_loft_does_not_count()
    {
        var events = new[]
        {
            Arr("L2", 1, At("06:30:00"), "A"), // A visits B's loft first
            Arr("L1", 1, At("07:00:00"), "A"),
        };

        var report = Compute(Race(), events);
        Assert.Equal([("A", 1000m)], Results(report));
        Assert.Equal(IgnoreReason.ForeignLoft, Ignored(report, "L2", 1));
        Assert.True(report.LoftFilterApplied);
    }

    [Fact]
    public void Rule_4_3_foreign_loft_only_means_not_arrived()
    {
        var report = Compute(Race(), [Arr("L1", 1, At("06:50:00"), "B"), Arr("L1", 2, At("07:00:00"), "A")]);
        Assert.Equal([("A", 1000m)], Results(report));
        Assert.Equal(EntryStatus.NotArrived, EntryOf(report, "B").Status);
    }

    [Fact]
    public void Rule_4_3_safety_net_disables_loft_filter_when_no_timer_id_matches_any_loft_id()
    {
        // Timers are named T-1/T-2 while lofts are L1/L2: namespaces differ, filter must be off.
        var report = Compute(Race(), [Arr("T-1", 1, At("07:00:00"), "A"), Arr("T-2", 1, At("07:00:00"), "B")]);

        Assert.False(report.LoftFilterApplied);
        Assert.Equal([("A", 1000m), ("B", 500m)], Results(report));
    }

    [Fact]
    public void Rule_4_3_safety_net_with_scenario_style_ids_TMR_vs_loft()
    {
        // All tests/scenarios files name timers TMR-A while lofts are loft-a: the filter must switch off.
        var race = Race(
            entries: [new Entry("UA-1", "loft-a"), new Entry("UA-2", "loft-b")],
            distances: new Dictionary<string, decimal> { ["loft-a"] = 60000m, ["loft-b"] = 30000m });
        var report = Compute(race, [Arr("TMR-A", 1, At("07:00:00"), "UA-1"), Arr("TMR-B", 1, At("07:00:00"), "UA-2")]);

        Assert.False(report.LoftFilterApplied);
        Assert.Equal([("UA-1", 1000m), ("UA-2", 500m)], Results(report));
    }

    [Fact]
    public void Rule_4_3_filter_applies_when_timer_id_equals_loft_id_as_in_simulator()
    {
        var race = Race(
            entries: [new Entry("UA-1", "loft-a"), new Entry("UA-2", "loft-b")],
            distances: new Dictionary<string, decimal> { ["loft-a"] = 60000m, ["loft-b"] = 30000m });
        var report = Compute(race, [Arr("loft-b", 1, At("06:30:00"), "UA-1"), Arr("loft-a", 1, At("07:00:00"), "UA-1")]);

        Assert.True(report.LoftFilterApplied);
        Assert.Equal([("UA-1", 1000m)], Results(report));
        Assert.Equal(IgnoreReason.ForeignLoft, Ignored(report, "loft-b", 1));
    }

    // ---------- 4.4 finish ----------

    [Fact]
    public void Rule_4_4_arrivals_at_or_before_release_are_ignored_and_first_after_release_wins()
    {
        var events = new[]
        {
            Arr("L1", 1, At("05:00:00"), "A"),
            Arr("L1", 2, At("06:00:00"), "A"), // exactly at release: not strictly after
            Arr("L1", 3, At("07:00:00"), "A"),
            Arr("L1", 4, At("07:10:00"), "A"), // re-entry
        };

        var report = Compute(Race(), events);
        Assert.Equal([("A", 1000m)], Results(report));
        Assert.Equal(IgnoreReason.BeforeRelease, Ignored(report, "L1", 1));
        Assert.Equal(IgnoreReason.BeforeRelease, Ignored(report, "L1", 2));
        Assert.Equal(IgnoreReason.ReEntry, Ignored(report, "L1", 4));
        Assert.Equal(3, EntryOf(report, "A").Finish!.Seq);
    }

    [Fact]
    public void Rule_4_4_finish_is_earliest_true_time_not_lowest_seq_or_input_order()
    {
        // After an outage, a later seq can carry a smaller raw clock; ordering must use corrected true time.
        var reset = Day("2000-01-01T00:00:00Z");
        var events = new[]
        {
            Arr("L1", 1, At("07:00:00"), "A"),
            Pow("L1", 2, reset),
            Arr("L1", 3, reset.AddMinutes(1), "A"),
            Chk("L1", 4, reset.AddMinutes(2), At("08:02:00")),
        };

        var report = Compute(Race(), events);
        Assert.Equal(1, EntryOf(report, "A").Finish!.Seq);
        Assert.Equal(IgnoreReason.ReEntry, Ignored(report, "L1", 3));
    }

    [Fact]
    public void Rule_4_4_arrival_tagged_with_another_race_is_not_a_candidate()
    {
        var report = Compute(Race(), [Arr("L1", 1, At("07:00:00"), "A", race: "OTHER")]);
        Assert.Empty(report.Results);
        Assert.Equal(EntryStatus.NotArrived, EntryOf(report, "A").Status);
    }

    [Fact]
    public void Rule_4_4_bird_without_candidate_is_omitted()
    {
        var report = Compute(Race(), [Arr("L1", 1, At("07:00:00"), "A")]);
        Assert.DoesNotContain(report.Results, r => r.Ring == "B");
        Assert.Equal(EntryStatus.NotArrived, EntryOf(report, "B").Status);
    }

    [Fact]
    public void Rule_4_4_release_with_offset_is_compared_as_instant()
    {
        var race = Race(release: Day("2026-06-01T09:00:00+03:00"));
        var report = Compute(race, [Arr("L1", 1, At("07:00:00"), "A")]);
        Assert.Equal([("A", 1000m)], Results(report));
    }

    // ---------- 4.5 speed ----------

    [Fact]
    public void Rule_4_5_speed_is_metres_per_minute_with_fractional_seconds()
    {
        // 60000 m in 3600.5 s → 999.86113... m/min
        var report = Compute(Race(), [Arr("L1", 1, At("07:00:00.5"), "A")]);
        Assert.Equal([("A", 999.86m)], Results(report));
        Assert.Equal(3600.5m, EntryOf(report, "A").Finish!.FlightSeconds);
    }

    [Fact]
    public void Rule_4_5_rounding_is_midpoint_away_from_zero()
    {
        // 60 s flight → speed equals the distance exactly: 1000.005 → 1000.01 (banker's would give 1000.00).
        var race = Race(distances: new Dictionary<string, decimal> { ["L1"] = 1000.005m, ["L2"] = 1000.015m });
        var report = Compute(race, [Arr("L1", 1, At("06:01:00"), "A"), Arr("L2", 1, At("06:01:00"), "B")]);
        Assert.Equal([("B", 1000.02m), ("A", 1000.01m)], Results(report));
    }

    [Fact]
    public void Rule_4_5_multiply_first_then_divide_once_exact_midpoint_1240_125_rounds_to_1240_13()
    {
        // 102517 m * 60 / 4960 s = 1240.125 exactly. The old formula 102517 / (4960 / 60) divides an inexact
        // 82.666… in decimal and yields 1240.12; the SPEC §4.5 formula must give 1240.13.
        var race = Race(
            entries: [new Entry("A", "L1")],
            distances: new Dictionary<string, decimal> { ["L1"] = 102517m });
        var report = Compute(race, [Arr("L1", 1, Release.AddSeconds(4960), "A")]);

        Assert.Equal([("A", 1240.13m)], Results(report));
        Assert.Equal(4960m, EntryOf(report, "A").Finish!.FlightSeconds);
        Assert.NotEqual(1240.13m, Math.Round(102517m / (4960m / 60m), 2, MidpointRounding.AwayFromZero)); // documents the trap
    }

    [Fact]
    public void Rule_4_5_fractional_flight_seconds_use_exact_decimal_ticks()
    {
        // 60000 m * 60 / 3600.0000001 s — sub-microsecond precision must survive (ticks → decimal, no double).
        var report = Compute(Race(entries: [new Entry("A", "L1")]), [Arr("L1", 1, Release.AddTicks(36_000_000_001), "A")]);
        Assert.Equal(3600.0000001m, EntryOf(report, "A").Finish!.FlightSeconds);
        Assert.Equal([("A", 1000m)], Results(report));
    }

    [Fact]
    public void Rule_4_5_sort_uses_unrounded_speed()
    {
        // Both round to 1000.00; "Z" is faster unrounded, so it comes first even though "A" < "Z".
        var race = Race(
            entries: [new Entry("A", "L1"), new Entry("Z", "L2")],
            distances: new Dictionary<string, decimal> { ["L1"] = 1000.001m, ["L2"] = 1000.004m });
        var report = Compute(race, [Arr("L1", 1, At("06:01:00"), "A"), Arr("L2", 1, At("06:01:00"), "Z")]);
        Assert.Equal([("Z", 1000.00m), ("A", 1000.00m)], Results(report));
    }

    [Fact]
    public void Rule_4_5_exact_ties_are_ordered_by_ring_ordinal()
    {
        var race = Race(
            entries: [new Entry("b", "L1"), new Entry("B", "L2")],
            distances: new Dictionary<string, decimal> { ["L1"] = 60000m, ["L2"] = 60000m });
        var report = Compute(race, [Arr("L1", 1, At("07:00:00"), "b"), Arr("L2", 1, At("07:00:00"), "B")]);
        Assert.Equal(["B", "b"], report.Results.Select(r => r.Ring));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("-5")]
    public void Rule_4_5_missing_or_non_positive_distance_is_omitted_with_finding(string? distance)
    {
        var distances = new Dictionary<string, decimal> { ["L2"] = 30000m };
        if (distance is not null)
        {
            distances["L1"] = decimal.Parse(distance, System.Globalization.CultureInfo.InvariantCulture);
        }

        var report = Compute(
            Race(distances: distances),
            [Arr("L1", 1, At("07:00:00"), "A"), Arr("L2", 1, At("07:00:00"), "B")]);

        Assert.Equal([("B", 500m)], Results(report));
        Assert.Equal(EntryStatus.NoDistance, EntryOf(report, "A").Status);
        Assert.Single(Findings(report, FindingCode.MissingDistance));
    }

    [Fact]
    public void Rule_4_5_results_sorted_fastest_first()
    {
        var report = Compute(Race(), [Arr("L2", 1, At("06:20:00"), "B"), Arr("L1", 1, At("07:00:00"), "A")]);
        Assert.Equal([("B", 1500m), ("A", 1000m)], Results(report));
    }
}
