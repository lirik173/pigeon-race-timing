namespace PigeonClub.Domain;

/// <summary>A timer event with its clock correction (SPEC §4.1).</summary>
public sealed record CorrectedEvent(
    TimerEvent Event,
    int Segment,
    TimeSpan? Offset,
    long? ClockCheckSeq)
{
    public DateTimeOffset? TrueTime => Offset is { } o ? Event.Clock + o : null;
    public bool IsKnown => Offset is not null;
}

/// <summary>
/// SPEC §4.1. Per timer, ordered by <c>seq</c>:
/// segment = number of <c>power_on</c> events with seq ≤ the event's seq (a power_on starts its own segment);
/// offset = true_time − clock of a clock_check in the same segment: the nearest one with seq ≥ the event's seq,
/// otherwise the last one before it; segment 0 without a check → 0; segment ≥ 1 without a check → unknown.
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
            if (e.Type == TimerEventType.ClockCheck && e.TrueTime is { } trueTime)
            {
                if (!checks.TryGetValue(segments[i], out var list))
                {
                    list = [];
                    checks[segments[i]] = list;
                }

                list.Add((e.Seq, trueTime - e.Clock));
            }
        }

        var result = new List<CorrectedEvent>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            var e = ordered[i];
            var seg = segments[i];
            TimeSpan? offset = null;
            long? checkSeq = null;

            if (checks.TryGetValue(seg, out var segChecks))
            {
                var following = segChecks.FirstOrDefault(c => c.Seq >= e.Seq);
                var chosen = segChecks.Any(c => c.Seq >= e.Seq) ? following : segChecks[^1];
                offset = chosen.Offset;
                checkSeq = chosen.Seq;
            }
            else if (seg == 0)
            {
                offset = TimeSpan.Zero;
            }

            result.Add(new CorrectedEvent(e, seg, offset, checkSeq));
        }

        return result;
    }
}
