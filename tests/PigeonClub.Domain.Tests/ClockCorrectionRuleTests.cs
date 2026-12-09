using PigeonClub.Domain;
using static PigeonClub.Domain.Tests.TestKit;

namespace PigeonClub.Domain.Tests;

/// <summary>SPEC §4.1 — clock correction per timer.</summary>
public class ClockCorrectionRuleTests
{
    [Fact]
    public void Rule_4_1_segment0_without_check_has_offset_zero()
    {
        var report = Compute(Race(), [Arr("L1", 1, At("07:00:00"), "A")]);

        Assert.Equal([("A", 1000m)], Results(report));
        var finish = EntryOf(report, "A").Finish!;
        Assert.Equal(0, finish.Segment);
        Assert.Equal(0m, finish.OffsetSeconds);
        Assert.Null(finish.ClockCheckSeq);
        Assert.Equal(At("07:00:00"), finish.TrueTime);
    }

    [Fact]
    public void Rule_4_1_power_on_starts_new_segment_and_arrival_is_pending_until_a_check_arrives()
    {
        // Outage at 06:30 true time; clock resets to 2000-01-01T00:00:00Z.
        var reset = Day("2000-01-01T00:00:00Z");
        var events = new List<TimerEvent>
        {
            Pow("L1", 1, reset),
            Arr("L1", 2, reset.AddMinutes(30), "A"), // true 07:00 (clock started at 06:30 true)
        };

        var pending = Compute(Race(), events);
        Assert.Empty(pending.Results);
        var entry = EntryOf(pending, "A");
        Assert.Equal(EntryStatus.PendingClock, entry.Status);
        Assert.Null(entry.Finish);
        Assert.Single(entry.Pending);
        Assert.Equal(1, entry.Pending[0].Segment);
        Assert.Null(entry.Pending[0].TrueTime);
        Assert.Equal(IgnoreReason.ClockUnknown, Ignored(pending, "L1", 2));

        // Judge checks at true 08:00 → clock shows reset + 1h30.
        events.Add(Chk("L1", 3, reset.AddMinutes(90), At("08:00:00")));
        var done = Compute(Race(), events);
        Assert.Equal([("A", 1000m)], Results(done));
        var finish = EntryOf(done, "A").Finish!;
        Assert.Equal(1, finish.Segment);
        Assert.Equal(3, finish.ClockCheckSeq);
        Assert.Equal(At("07:00:00"), finish.TrueTime);
    }

    [Fact]
    public void Rule_4_1_power_on_itself_belongs_to_the_segment_it_starts()
    {
        var reset = Day("2000-01-01T00:00:00Z");
        var corrected = ClockCorrection.CorrectTimer(
        [
            Arr("L1", 1, At("05:00:00"), "A"),
            Pow("L1", 2, reset),
            Chk("L1", 3, reset.AddHours(1), At("07:00:00")),
        ]);

        Assert.Equal([0, 1, 1], corrected.Select(c => c.Segment));
        Assert.Equal(At("06:00:00"), corrected[1].TrueTime);
    }

    [Fact]
    public void Rule_4_1_uses_nearest_following_check_in_the_same_segment()
    {
        var reset = Day("2000-01-01T00:00:00Z");
        // Two checks in segment 1 with different offsets (judge adjusted the clock in between).
        // The arrival (seq 3) must use the check at seq 4, not the one at seq 2 nor the one at seq 6.
        var events = new[]
        {
            Pow("L1", 1, reset),
            Chk("L1", 2, reset.AddMinutes(10), At("06:10:00")), // offset X
            Arr("L1", 3, reset.AddMinutes(70), "A"),
            Chk("L1", 4, reset.AddMinutes(80), At("07:20:00").AddSeconds(-30)), // offset X - 30 s
            Chk("L1", 6, reset.AddMinutes(90), At("07:30:00").AddSeconds(-60)),
        };

        var report = Compute(Race(), events);
        var finish = EntryOf(report, "A").Finish!;
        Assert.Equal(4, finish.ClockCheckSeq);
        Assert.Equal(At("07:09:30"), finish.TrueTime);
    }

    [Fact]
    public void Rule_4_1_falls_back_to_last_preceding_check_when_no_check_follows_in_segment()
    {
        var reset = Day("2000-01-01T00:00:00Z");
        var events = new[]
        {
            Pow("L1", 1, reset),
            Chk("L1", 2, reset.AddMinutes(10), At("06:10:00")),
            Chk("L1", 3, reset.AddMinutes(20), At("06:20:00")),
            Arr("L1", 4, reset.AddMinutes(60), "A"),
        };

        var finish = EntryOf(Compute(Race(), events), "A").Finish!;
        Assert.Equal(3, finish.ClockCheckSeq);
        Assert.Equal(At("07:00:00"), finish.TrueTime);
    }

    [Fact]
    public void Rule_4_1_check_from_another_segment_is_not_used()
    {
        var reset = Day("2000-01-01T00:00:00Z");
        var events = new[]
        {
            Pow("L1", 1, reset),
            Arr("L1", 2, reset.AddMinutes(60), "A"),
            Pow("L1", 3, reset),
            Chk("L1", 4, reset.AddMinutes(5), At("09:00:00")),
        };

        var report = Compute(Race(), events);
        Assert.Empty(report.Results);
        Assert.Equal(EntryStatus.PendingClock, EntryOf(report, "A").Status);
    }

    [Fact]
    public void Rule_4_1_segment0_offset_is_always_zero_even_with_a_deviating_check()
    {
        // SPEC §4.1 rev 2: the clock is right until the first outage, so a disagreeing segment-0 check is only a
        // finding (PRE_OUTAGE_DEVIATION), never applied.
        var events = new[]
        {
            Arr("L1", 1, At("07:00:00"), "A"),
            Chk("L1", 2, At("08:00:00"), At("08:00:10")),
        };

        var report = Compute(Race(), events);
        var finish = EntryOf(report, "A").Finish!;
        Assert.Equal(0m, finish.OffsetSeconds);
        Assert.Null(finish.ClockCheckSeq);
        Assert.Equal(At("07:00:00"), finish.TrueTime);
        Assert.Equal([("A", 1000m)], Results(report));
        Assert.Single(Findings(report, FindingCode.PreOutageDeviation));
    }

    [Fact]
    public void Rule_4_1_check_of_a_segment_whose_power_on_is_in_flight_is_not_applied_to_pre_outage_arrivals()
    {
        // power_on seq 2 has not arrived yet, so the reset-segment check (seq 4) looks like a segment-0 check.
        // Rev 1 applied it and published a wildly wrong provisional speed for A (red-team P7, code review #12).
        var reset = Day("2000-01-01T00:00:00Z");
        var events = new[]
        {
            Arr("L1", 1, At("07:00:00"), "A"),
            Chk("L1", 4, reset.AddMinutes(60), At("08:00:00")),
        };

        var report = Compute(Race(), events);
        Assert.Equal([("A", 1000m)], Results(report));
        Assert.Equal(At("07:00:00"), EntryOf(report, "A").Finish!.TrueTime);
    }

    [Fact]
    public void Rule_4_1_check_applies_to_events_before_and_after_it()
    {
        var reset = Day("2000-01-01T00:00:00Z");
        var events = new[]
        {
            Pow("L1", 1, reset),
            Arr("L1", 2, reset.AddMinutes(30), "A"), // before the check
            Chk("L1", 3, reset.AddMinutes(60), At("07:00:00")),
            Arr("L1", 4, reset.AddMinutes(90), "X"), // after the check
        };

        var corrected = ClockCorrection.CorrectTimer(events);
        Assert.Equal(At("06:30:00"), corrected[1].TrueTime);
        Assert.Equal(At("07:30:00"), corrected[3].TrueTime);
    }

    [Fact]
    public void Rule_4_1_order_is_by_seq_not_by_input_order()
    {
        var reset = Day("2000-01-01T00:00:00Z");
        var events = new[]
        {
            Chk("L1", 3, reset.AddMinutes(60), At("07:30:00")),
            Arr("L1", 2, reset.AddMinutes(30), "A"),
            Pow("L1", 1, reset),
        };

        Assert.Equal([("A", 1000m)], Results(Compute(Race(), events)));
    }
}
