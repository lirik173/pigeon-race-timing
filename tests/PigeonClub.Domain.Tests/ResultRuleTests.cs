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
        Assert.True(EntryOf(report, "A").HomeTimerKnown);
    }

    [Fact]
    public void Rule_4_3_foreign_loft_only_means_not_arrived()
    {
        // B's home timer L2 exists (it reported in another race), so B's visit to L1 is not a finish.
        var events = new[]
        {
            Arr("L2", 1, At("05:00:00"), "Q", race: "R0"),
            Arr("L1", 1, At("06:50:00"), "B"),
            Arr("L1", 2, At("07:00:00"), "A"),
        };

        var report = Compute(Race(), events);
        Assert.Equal([("A", 1000m)], Results(report));
        Assert.Equal(EntryStatus.NotArrived, EntryOf(report, "B").Status);
        Assert.True(EntryOf(report, "B").HomeTimerKnown);
    }

    [Fact]
    public void Rule_4_3_without_a_home_timer_an_arrival_at_a_timer_not_named_like_any_loft_counts()
    {
        // No timer is named L2, so nothing links B to a timer: its arrival at timer T9 counts (SPEC §4.3).
        var report = Compute(Race(), [Arr("T9", 1, At("06:50:00"), "B"), Arr("L1", 1, At("07:00:00"), "A")]);
        Assert.Equal([("A", 1000m), ("B", 600m)], Results(report));
        Assert.False(EntryOf(report, "B").HomeTimerKnown);
    }

    [Fact]
    public void Rule_4_3_without_a_home_timer_an_arrival_at_another_entrys_loft_timer_is_foreign()
    {
        // Final review #9 (SPEC §4.3 rev 3): no timer is named L1, but timer L2 is provably B's loft, so A's
        // drop-in there at 06:40 is a foreign visit and A is ranked by its arrival at T9 at 07:00.
        var events = new[]
        {
            Arr("L2", 1, At("06:40:00"), "A"),
            Arr("L2", 2, At("06:50:00"), "B"),
            Arr("T9", 1, At("07:00:00"), "A"),
        };

        var report = Compute(Race(), events);

        Assert.Equal([("A", 1000m), ("B", 600m)], Results(report));
        Assert.False(EntryOf(report, "A").HomeTimerKnown);
        Assert.Equal(IgnoreReason.ForeignLoft, Ignored(report, "L2", 1));
        Assert.Equal("T9", EntryOf(report, "A").Finish!.TimerId);
    }

    [Fact]
    public void Rule_4_3_a_loft_named_timer_is_foreign_only_for_other_entries_of_the_same_race()
    {
        // Timer L5 is named like a loft of no entry of R1 (say, a loft entered in another race): A's arrival counts.
        var report = Compute(Race(), [Arr("L5", 1, At("07:00:00"), "A")]);

        Assert.Equal([("A", 1000m)], Results(report));
        Assert.False(EntryOf(report, "A").HomeTimerKnown);
    }

    [Fact]
    public void Rule_4_3_home_loft_is_decided_per_entry_timers_L1_and_T2_both_ranked()
    {
        // Loft L1's timer is named L1, loft L2's timer is named T2. Rev 1 switched the filter on for the whole race
        // and dropped B as foreign_loft.
        var report = Compute(Race(), [Arr("L1", 1, At("07:00:00"), "A"), Arr("T2", 1, At("06:40:00"), "B")]);

        Assert.Equal([("A", 1000m), ("B", 750m)], Results(report));
        Assert.True(EntryOf(report, "A").HomeTimerKnown);
        Assert.False(EntryOf(report, "B").HomeTimerKnown);
    }

    [Fact]
    public void Rule_4_3_foreign_visit_before_home_arrival_with_matching_ids_home_arrival_wins()
    {
        var events = new[]
        {
            Arr("L2", 1, At("06:30:00"), "A"), // A drops in at B's loft first
            Arr("L2", 2, At("06:40:00"), "B"),
            Arr("L1", 1, At("07:00:00"), "A"),
        };

        var report = Compute(Race(), events);
        Assert.Equal([("A", 1000m), ("B", 750m)], Results(report));
        Assert.Equal("L1", EntryOf(report, "A").Finish!.TimerId);
        Assert.Equal(IgnoreReason.ForeignLoft, Ignored(report, "L2", 1));
    }

    [Fact]
    public void Rule_4_3_unrelated_unentered_birds_timer_does_not_affect_other_entries()
    {
        // Loft L3's timer (named L3) only ever saw an un-entered bird. It makes L3 a known home timer for C,
        // and nothing else: A and B, whose timers follow no naming convention, are still ranked.
        var race = Race(
            entries: [new Entry("A", "L1"), new Entry("B", "L2"), new Entry("C", "L3")],
            distances: new Dictionary<string, decimal> { ["L1"] = 60000m, ["L2"] = 30000m, ["L3"] = 45000m });
        var events = new[]
        {
            Arr("T-A", 1, At("07:00:00"), "A"),
            Arr("T-B", 1, At("06:40:00"), "B"),
            Arr("L3", 1, At("06:50:00"), "X"),
        };

        var report = Compute(race, events);
        Assert.Equal([("A", 1000m), ("B", 750m)], Results(report));
        Assert.False(EntryOf(report, "A").HomeTimerKnown);
        Assert.False(EntryOf(report, "B").HomeTimerKnown);
        Assert.True(EntryOf(report, "C").HomeTimerKnown);
        Assert.Equal(IgnoreReason.NotEntered, Ignored(report, "L3", 1));
    }

    [Fact]
    public void Rule_4_3_home_timer_is_known_from_any_event_type_of_any_race()
    {
        // Timer L1 only sent a power_on (no race id): it still identifies A's home timer.
        var report = Compute(
            Race(),
            [Pow("L1", 1, Day("2000-01-01T00:00:00Z")), Arr("T9", 1, At("07:00:00"), "A")]);

        Assert.Empty(report.Results);
        Assert.True(EntryOf(report, "A").HomeTimerKnown);
        Assert.Equal(IgnoreReason.ForeignLoft, Ignored(report, "T9", 1));
    }

    [Fact]
    public void Rule_4_3_no_home_timer_for_any_entry_when_no_timer_id_matches_a_loft_id()
    {
        // Timers are named T-1/T-2 while lofts are L1/L2: no entry has a home timer, so every arrival counts.
        var report = Compute(Race(), [Arr("T-1", 1, At("07:00:00"), "A"), Arr("T-2", 1, At("07:00:00"), "B")]);

        Assert.All(report.Entries, e => Assert.False(e.HomeTimerKnown));
        Assert.Equal([("A", 1000m), ("B", 500m)], Results(report));
    }

    [Fact]
    public void Rule_4_3_no_home_timer_with_scenario_style_ids_TMR_vs_loft()
    {
        // All tests/scenarios files name timers TMR-A while lofts are loft-a: no entry has a home timer.
        var race = Race(
            entries: [new Entry("UA-1", "loft-a"), new Entry("UA-2", "loft-b")],
            distances: new Dictionary<string, decimal> { ["loft-a"] = 60000m, ["loft-b"] = 30000m });
        var report = Compute(race, [Arr("TMR-A", 1, At("07:00:00"), "UA-1"), Arr("TMR-B", 1, At("07:00:00"), "UA-2")]);

        Assert.All(report.Entries, e => Assert.False(e.HomeTimerKnown));
        Assert.Equal([("UA-1", 1000m), ("UA-2", 500m)], Results(report));
    }

    [Fact]
    public void Rule_4_3_filter_applies_when_timer_id_equals_loft_id_as_in_simulator()
    {
        var race = Race(
            entries: [new Entry("UA-1", "loft-a"), new Entry("UA-2", "loft-b")],
            distances: new Dictionary<string, decimal> { ["loft-a"] = 60000m, ["loft-b"] = 30000m });
        var report = Compute(race, [Arr("loft-b", 1, At("06:30:00"), "UA-1"), Arr("loft-a", 1, At("07:00:00"), "UA-1")]);

        Assert.True(EntryOf(report, "UA-1").HomeTimerKnown);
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
        // No timer is named L1, so both timers count. TX#5 has the higher seq but the earlier true time.
        var events = new[]
        {
            Arr("TY", 1, At("07:00:00"), "A"),
            Arr("TX", 5, At("06:50:00"), "A"),
        };
        var race = Race(entries: [new Entry("A", "L1")]);

        foreach (var order in new[] { events, Enumerable.Reverse(events).ToArray() })
        {
            var report = Compute(race, order);
            Assert.Equal(("TX", 5L), (EntryOf(report, "A").Finish!.TimerId, EntryOf(report, "A").Finish!.Seq));
            Assert.Equal(IgnoreReason.ReEntry, Ignored(report, "TY", 1));
        }
    }

    [Fact]
    public void Rule_4_4_after_an_outage_a_smaller_raw_clock_does_not_make_a_later_arrival_the_finish()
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

    // ---------- 4.4 pending guard (revision 2) ----------

    private static readonly DateTimeOffset Reset = Day("2000-01-01T00:00:00Z");

    [Fact]
    public void Rule_4_4_pending_guard_unchecked_first_entry_and_checked_re_entry_is_pending_not_ranked()
    {
        var events = new[]
        {
            Pow("L1", 1, Reset),                                // outage at true 06:30, segment 1 never checked
            Arr("L1", 2, Reset.AddMinutes(30), "A"),            // the real first entry (true 07:00), time unknown
            Pow("L1", 4, Reset),                                // second outage at true 07:10
            Chk("L1", 5, Reset.AddMinutes(10), At("07:20:00")),
            Arr("L1", 6, Reset.AddMinutes(20), "A"),            // re-entry, true 07:30, time known
        };

        var report = Compute(Race(entries: [new Entry("A", "L1")]), events);

        Assert.Empty(report.Results);
        Assert.Equal(EntryStatus.PendingClock, EntryOf(report, "A").Status);
        Assert.Equal(2, Assert.Single(EntryOf(report, "A").Pending).Seq);
        Assert.Equal(IgnoreReason.ClockUnknown, Ignored(report, "L1", 2));
    }

    [Fact]
    public void Rule_4_4_pending_guard_power_on_opening_the_finish_segment_at_or_before_release_makes_it_final()
    {
        var events = new[]
        {
            Pow("L1", 1, Reset),                                // outage at true 05:00, segment 1 never checked
            Arr("L1", 2, Reset.AddMinutes(10), "A"),            // pre-release visit (true 05:10), time unknown
            Pow("L1", 3, Reset),                                // second outage at true 05:30 <= release
            Chk("L1", 4, Reset.AddMinutes(60), At("06:30:00")),
            Arr("L1", 5, Reset.AddMinutes(90), "A"),            // true 07:00
        };

        var report = Compute(Race(entries: [new Entry("A", "L1")]), events);

        Assert.Equal([("A", 1000m)], Results(report));
        Assert.Equal(5, EntryOf(report, "A").Finish!.Seq);
        Assert.Equal(IgnoreReason.ClockUnknown, Ignored(report, "L1", 2));
    }

    [Fact]
    public void Rule_4_4_pending_guard_after_the_missing_check_arrives_bird_is_ranked_by_true_first_entry()
    {
        var events = new[]
        {
            Pow("L1", 1, Reset),
            Arr("L1", 2, Reset.AddMinutes(30), "A"),
            Chk("L1", 3, Reset.AddMinutes(35), At("07:05:00")), // the late check of segment 1: offset 06:30
            Pow("L1", 4, Reset),
            Chk("L1", 5, Reset.AddMinutes(10), At("07:20:00")),
            Arr("L1", 6, Reset.AddMinutes(20), "A"),
        };

        var report = Compute(Race(entries: [new Entry("A", "L1")]), events);

        Assert.Equal([("A", 1000m)], Results(report));
        Assert.Equal(2, EntryOf(report, "A").Finish!.Seq);
        Assert.Equal(IgnoreReason.ReEntry, Ignored(report, "L1", 6));
    }

    [Fact]
    public void Rule_4_4_pending_guard_unknown_candidate_with_higher_seq_is_a_re_entry()
    {
        var events = new[]
        {
            Arr("L1", 1, At("07:00:00"), "A"),
            Pow("L1", 2, Reset),
            Arr("L1", 3, Reset.AddMinutes(5), "A"),
        };

        var report = Compute(Race(entries: [new Entry("A", "L1")]), events);
        Assert.Equal([("A", 1000m)], Results(report));
    }

    [Fact]
    public void Rule_4_4_pending_guard_unknown_candidate_on_another_timer_with_no_known_event_keeps_bird_pending()
    {
        // No home timer is known for A (no timer named L1), so both timers' arrivals are candidates.
        var events = new[]
        {
            Pow("TX", 1, Reset),
            Arr("TX", 2, Reset.AddMinutes(30), "A"),
            Arr("TY", 1, At("07:30:00"), "A"),
        };

        var report = Compute(Race(entries: [new Entry("A", "L1")]), events);
        Assert.Empty(report.Results);
        Assert.Equal(EntryStatus.PendingClock, EntryOf(report, "A").Status);
    }

    // ---------- 4.4 pending guard (revision 3: timer-agnostic) ----------

    [Fact]
    public void Rule_4_4_pending_guard_unknown_candidate_on_another_timer_provably_pre_release_is_irrelevant()
    {
        // Final review #2 reproduction: TX#3 opens segment 2 at true 05:30 <= release, so TX#2 happened before release.
        var events = new[]
        {
            Pow("TX", 1, Reset),
            Arr("TX", 2, Reset.AddMinutes(10), "A"),           // segment 1, never checked
            Pow("TX", 3, Reset),                                // true 05:30
            Chk("TX", 4, Reset.AddMinutes(1), At("05:31:00")),
            Arr("TY", 1, At("07:00:00"), "A"),
        };

        var report = Compute(Race(entries: [new Entry("A", "L1")]), events);

        Assert.Equal([("A", 1000m)], Results(report));
        Assert.Equal(("TY", 1L), (EntryOf(report, "A").Finish!.TimerId, EntryOf(report, "A").Finish!.Seq));
        Assert.Equal(IgnoreReason.ClockUnknown, Ignored(report, "TX", 2));
    }

    [Fact]
    public void Rule_4_4_pending_guard_unknown_candidate_on_another_timer_provably_after_the_finish_is_irrelevant()
    {
        // TX#1 (an un-entered bird, segment 0) is known at 07:10, later than A's finish at TY 07:00,
        // so A's unknown arrival TX#3 happened after the finish: a re-entry.
        var events = new[]
        {
            Arr("TX", 1, At("07:10:00"), "X"),
            Pow("TX", 2, Reset),
            Arr("TX", 3, Reset.AddMinutes(5), "A"),
            Arr("TY", 1, At("07:00:00"), "A"),
        };

        var report = Compute(Race(entries: [new Entry("A", "L1")]), events);

        Assert.Equal([("A", 1000m)], Results(report));
        Assert.Equal("TY", EntryOf(report, "A").Finish!.TimerId);
    }

    [Fact]
    public void Rule_4_4_pending_guard_unknown_candidate_on_another_timer_bounded_on_neither_side_keeps_bird_pending()
    {
        // TX#1 is known at 06:30: after release and before the finish, so TX#3 may still be the real first entry.
        var events = new[]
        {
            Arr("TX", 1, At("06:30:00"), "X"),
            Pow("TX", 2, Reset),
            Arr("TX", 3, Reset.AddMinutes(5), "A"),
            Arr("TY", 1, At("07:00:00"), "A"),
        };

        var report = Compute(Race(entries: [new Entry("A", "L1")]), events);

        Assert.Empty(report.Results);
        Assert.Equal(EntryStatus.PendingClock, EntryOf(report, "A").Status);
        Assert.Equal(3, Assert.Single(EntryOf(report, "A").Pending).Seq);
    }

    [Fact]
    public void Rule_4_4_pending_guard_without_a_finish_provably_pre_release_unknown_arrivals_mean_not_arrived()
    {
        // Final review #3: L1#3 opens segment 2 at true 05:30, so L1#2 was before release; nothing can still finish.
        var events = new[]
        {
            Pow("L1", 1, Reset),
            Arr("L1", 2, Reset.AddMinutes(10), "A"),
            Pow("L1", 3, Reset),
            Chk("L1", 4, Reset.AddMinutes(1), At("05:31:00")),
        };

        var report = Compute(Race(entries: [new Entry("A", "L1")]), events);

        Assert.Empty(report.Results);
        Assert.Equal(EntryStatus.NotArrived, EntryOf(report, "A").Status);
        Assert.Equal(IgnoreReason.ClockUnknown, Ignored(report, "L1", 2));
    }

    [Fact]
    public void Rule_4_4_pending_guard_without_a_finish_an_unbounded_unknown_arrival_keeps_bird_pending()
    {
        var events = new[]
        {
            Pow("L1", 1, Reset),
            Arr("L1", 2, Reset.AddMinutes(10), "A"),
        };

        var report = Compute(Race(entries: [new Entry("A", "L1")]), events);

        Assert.Equal(EntryStatus.PendingClock, EntryOf(report, "A").Status);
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
