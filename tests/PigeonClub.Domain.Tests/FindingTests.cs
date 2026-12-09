using PigeonClub.Domain;
using static PigeonClub.Domain.Tests.TestKit;

namespace PigeonClub.Domain.Tests;

/// <summary>SPEC §5 — one test (at least) per finding code.</summary>
public class FindingTests
{
    private static readonly DateTimeOffset Reset = Day("2000-01-01T00:00:00Z");

    [Fact]
    public void Finding_CLOCK_REGRESSION_raw_clock_goes_back_within_a_segment()
    {
        var report = Compute(Race(), [Arr("L1", 1, At("07:00:00"), "A"), Arr("L1", 2, At("06:50:00"), "X")]);
        var f = Assert.Single(Findings(report, FindingCode.ClockRegression));
        Assert.Equal("L1", f.TimerId);
        Assert.Equal([1L, 2L], f.Seqs);
        Assert.Equal(Severity.Error, f.Severity);
    }

    [Fact]
    public void Finding_CLOCK_REGRESSION_not_raised_across_a_power_outage()
    {
        var report = Compute(Race(), [Arr("L1", 1, At("07:00:00"), "A"), Pow("L1", 2, Reset), Chk("L1", 3, Reset.AddMinutes(1), At("07:30:00"))]);
        Assert.Empty(Findings(report, FindingCode.ClockRegression));
        Assert.Empty(Findings(report, FindingCode.TrueTimeRegression));
    }

    [Fact]
    public void Finding_TRUE_TIME_REGRESSION_corrected_time_goes_back_across_segments()
    {
        var events = new[]
        {
            Arr("L1", 1, At("07:00:00"), "A"),
            Pow("L1", 2, Reset),
            Arr("L1", 3, Reset.AddMinutes(1), "X"),
            Chk("L1", 4, Reset.AddMinutes(2), At("06:56:00")), // → seq 3 true 06:55 < 07:00
        };

        var f = Assert.Single(Findings(Compute(Race(), events), FindingCode.TrueTimeRegression));
        Assert.Equal("L1", f.TimerId);
    }

    [Fact]
    public void Finding_CHECK_MISMATCH_two_checks_in_one_segment_disagree_by_more_than_1s()
    {
        var events = new[]
        {
            Pow("L1", 1, Reset),
            Arr("L1", 2, Reset.AddMinutes(60), "A"),
            Chk("L1", 3, Reset.AddMinutes(70), At("07:10:00")),
            Chk("L1", 4, Reset.AddMinutes(80), At("07:20:05")),
        };

        var f = Assert.Single(Findings(Compute(Race(), events), FindingCode.CheckMismatch));
        Assert.Equal([3L, 4L], f.Seqs);
    }

    [Fact]
    public void Finding_CHECK_MISMATCH_not_raised_within_tolerance()
    {
        var events = new[]
        {
            Pow("L1", 1, Reset),
            Arr("L1", 2, Reset.AddMinutes(60), "A"),
            Chk("L1", 3, Reset.AddMinutes(70), At("07:10:00")),
            Chk("L1", 4, Reset.AddMinutes(80), At("07:20:01")),
        };

        Assert.Empty(Findings(Compute(Race(), events), FindingCode.CheckMismatch));
    }

    [Fact]
    public void Finding_PRE_OUTAGE_DEVIATION_check_before_first_outage_with_nonzero_offset()
    {
        var events = new[]
        {
            Arr("L1", 1, At("07:00:00"), "A"),
            Chk("L1", 2, At("08:00:00"), At("08:00:10")),
        };

        var f = Assert.Single(Findings(Compute(Race(), events), FindingCode.PreOutageDeviation));
        Assert.Equal([2L], f.Seqs);
    }

    [Fact]
    public void Finding_PRE_OUTAGE_DEVIATION_not_raised_for_exact_clock()
    {
        var events = new[]
        {
            Arr("L1", 1, At("07:00:00"), "A"),
            Chk("L1", 2, At("08:00:00"), At("08:00:00")),
        };

        Assert.Empty(Findings(Compute(Race(), events), FindingCode.PreOutageDeviation));
    }

    [Fact]
    public void Finding_UNCHECKED_SEGMENT_arrivals_after_outage_without_check()
    {
        var report = Compute(Race(), [Pow("L1", 1, Reset), Arr("L1", 2, Reset.AddMinutes(60), "A")]);
        var f = Assert.Single(Findings(report, FindingCode.UncheckedSegment));
        Assert.Equal([2L], f.Seqs);
    }

    [Fact]
    public void Finding_SEQ_GAP_missing_seq_numbers_below_max()
    {
        var report = Compute(Race(), [Arr("L1", 1, At("07:00:00"), "A"), Arr("L1", 4, At("07:10:00"), "A")]);
        var f = Assert.Single(Findings(report, FindingCode.SeqGap));
        Assert.Equal([2L, 3L], f.Seqs);
        Assert.Equal(Severity.Info, f.Severity); // SPEC §5: a gap is a hint, never evidence of cheating
    }

    [Fact]
    public void Finding_SEQ_GAP_count_is_exact_for_extreme_seqs()
    {
        var report = Compute(Race(), [Arr("L1", long.MinValue, At("07:00:00"), "A"), Arr("L1", long.MaxValue, At("07:10:00"), "A")]);
        var f = Assert.Single(Findings(report, FindingCode.SeqGap));
        Assert.Contains("18446744073709551614 missing seq", f.Message);
        Assert.Equal(50, f.Seqs.Count);
    }

    [Fact]
    public void Finding_SEQ_GAP_not_raised_for_contiguous_seq()
    {
        var report = Compute(Race(), [Arr("L1", 1, At("07:00:00"), "A"), Arr("L1", 2, At("07:10:00"), "A")]);
        Assert.Empty(Findings(report, FindingCode.SeqGap));
    }

    [Fact]
    public void Finding_CONFLICTING_DUPLICATE_for_timer_of_this_race_and_for_the_race_itself()
    {
        var conflicts = new[]
        {
            new Conflict("timer", "L1#1", "L1", 1),
            new Conflict("timer", "ZZ#1", "ZZ", 1), // unrelated timer: not reported for this race
            new Conflict("race", "R1", RaceId: "R1"),
            new Conflict("race", "R9", RaceId: "R9"),
        };

        var report = Compute(Race(), [Arr("L1", 1, At("07:00:00"), "A")], conflicts: conflicts);
        var found = Findings(report, FindingCode.ConflictingDuplicate);
        Assert.Equal(2, found.Count);
        Assert.Contains(found, f => f.TimerId == "L1" && f.Seqs.SequenceEqual([1L]));
        Assert.Contains(found, f => f.TimerId is null);
    }

    [Fact]
    public void Finding_IMPLAUSIBLE_SPEED_above_2500_is_flagged_but_still_ranked()
    {
        var report = Compute(Race(), [Arr("L1", 1, At("06:20:00"), "A")]);
        Assert.Equal([("A", 3000m)], Results(report));
        Assert.Single(Findings(report, FindingCode.ImplausibleSpeed));
    }

    [Fact]
    public void Finding_UNKNOWN_RING_AT_LOFT_unentered_ring_after_release_where_entered_bird_never_arrived()
    {
        var report = Compute(Race(), [Arr("L1", 1, At("07:00:00"), "NEW-RING")]);
        var f = Assert.Single(Findings(report, FindingCode.UnknownRingAtLoft));
        Assert.Equal("L1", f.TimerId);
        Assert.Equal(Severity.Info, f.Severity);
        Assert.Empty(report.Results); // only a hint: never changes results
    }

    [Fact]
    public void Finding_UNKNOWN_RING_AT_LOFT_not_raised_when_entered_bird_arrived_or_before_release()
    {
        var report = Compute(Race(), [Arr("L1", 1, At("05:00:00"), "NEW-RING"), Arr("L1", 2, At("07:00:00"), "A"), Arr("L1", 3, At("07:05:00"), "NEW-RING")]);
        Assert.Empty(Findings(report, FindingCode.UnknownRingAtLoft));
    }

    [Fact]
    public void Findings_do_not_change_results()
    {
        var events = new[]
        {
            Arr("L1", 1, At("07:00:00"), "A"),
            Arr("L1", 5, At("06:59:00"), "Q"),
            Chk("L1", 6, At("08:00:00"), At("08:00:00")),
        };

        var report = Compute(Race(), events, conflicts: [new Conflict("timer", "L1#1", "L1", 1)]);
        Assert.NotEmpty(report.Findings);
        Assert.Equal([("A", 1000m)], Results(report));
    }
}
