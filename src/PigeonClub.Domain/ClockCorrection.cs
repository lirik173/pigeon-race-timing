namespace PigeonClub.Domain;

/// <summary>A timer event with its clock correction (SPEC §4.1).</summary>
public sealed record CorrectedEvent(
    TimerEvent Event,
    int Segment,
    TimeSpan? Offset,
    long? ClockCheckSeq)
{
    /// <summary>Null when the offset is unknown, or when clock + offset leaves the date range (SPEC §4.0).</summary>
    public DateTimeOffset? TrueTime => Offset is { } o ? Shift(Event.Clock, o) : null;

    public bool IsKnown => TrueTime is not null;

    /// <summary>The offset is known but applying it leaves the representable date range (SPEC §4.0).</summary>
    public bool IsOutOfRange => Offset is not null && TrueTime is null;

    private static DateTimeOffset? Shift(DateTimeOffset clock, TimeSpan offset)
    {
        var max = DateTimeOffset.MaxValue.UtcTicks;
        var min = DateTimeOffset.MinValue.UtcTicks;
        var fits = offset.Ticks >= 0
            ? clock.UtcTicks <= max - offset.Ticks && clock.Ticks <= max - offset.Ticks
            : clock.UtcTicks >= min - offset.Ticks && clock.Ticks >= min - offset.Ticks;
        return fits ? clock + offset : null;
    }
}

/// <summary>
/// SPEC §4.1. Per timer, ordered by <c>seq</c>:
/// segment = number of <c>power_on</c> events with seq ≤ the event's seq (a power_on starts its own segment);
/// segment 0 → offset 0 always (the clock is right until the first outage; a disagreeing check there is only a
/// finding, revision 2); segment ≥ 1 → offset = true_time − clock of a clock_check in the same segment: the nearest
/// one with seq ≥ the event's seq, otherwise the last one before it; no check → unknown.
/// </summary>
public static class ClockCorrection
{
    /// <summary>
    /// Corrects one timer's events. Input must belong to a single timer and be unique by seq
    /// (call <see cref="RaceCalculator.Dedupe"/> first). Output is ordered by seq.
    /// </summary>
    public static IReadOnlyList<CorrectedEvent> CorrectTimer(IEnumerable<TimerEvent> timerEvents)
    {
        var ordered = timerEvents.OrderBy(e => e.Seq).ToList();

        var segments = new int[ordered.Count];
        var segment = 0;
        for (var i = 0; i < ordered.Count; i++)
        {
            if (ordered[i].Type == TimerEventType.PowerOn)
            {
                segment++;
            }

            segments[i] = segment;
        }

        // Checks per segment, ordered by seq.
        var checks = new Dictionary<int, List<(long Seq, TimeSpan Offset)>>();
        for (var i = 0; i < ordered.Count; i++)
        {
            var e = ordered[i];
            if (e.Type == TimerEventType.ClockCheck && e.CheckOffset is { } checkOffset)
            {
                if (!checks.TryGetValue(segments[i], out var list))
                {
                    list = [];
                    checks[segments[i]] = list;
                }

                list.Add((e.Seq, checkOffset));
            }
        }

        var result = new List<CorrectedEvent>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            var e = ordered[i];
            var seg = segments[i];
            TimeSpan? offset = null;
            long? checkSeq = null;

            if (seg == 0)
            {
                offset = TimeSpan.Zero;
            }
            else if (checks.TryGetValue(seg, out var segChecks))
            {
                var idx = segChecks.FindIndex(c => c.Seq >= e.Seq);
                var chosen = idx >= 0 ? segChecks[idx] : segChecks[^1];
                offset = chosen.Offset;
                checkSeq = chosen.Seq;
            }

            result.Add(new CorrectedEvent(e, seg, offset, checkSeq));
        }

        return result;
    }
}
