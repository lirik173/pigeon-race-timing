using static System.FormattableString;
using static PigeonClub.Domain.TimeMath;

namespace PigeonClub.Domain;

/// <summary>
/// SPEC §5 timer-integrity findings for one timer, as seen from one race: one method per finding code.
/// Regression and segment findings are limited to the race's window (its seq range and clock segments) so a
/// timer's old problems do not repeat in every later race.
/// </summary>
internal static class TimerIntegrityFindings
{
    private const int MaxSeqsInGapFinding = 50;
    private static readonly TimeSpan CheckMismatchTolerance = TimeSpan.FromSeconds(1);

    /// <param name="events">The timer's whole corrected history, ordered by seq.</param>
    /// <param name="raceArrivals">The timer's arrivals tagged with this race.</param>
    public static IEnumerable<Finding> For(string timerId, IReadOnlyList<CorrectedEvent> events, IReadOnlyList<CorrectedEvent> raceArrivals)
    {
        var window = RaceWindow.Of(raceArrivals);
        var findings = new List<Finding>();
        findings.AddRange(ClockRegressions(timerId, events, window));
        findings.AddRange(TrueTimeRegressions(timerId, events, window));

        foreach (var segmentGroup in events.GroupBy(e => e.Segment).Where(g => window.Segments.Contains(g.Key)))
        {
            var segment = segmentGroup.Key;
            var checks = segmentGroup.Where(e => e.Event.Type == TimerEventType.ClockCheck && e.Event.TrueTime is not null).ToList();
            findings.AddRange(CheckMismatches(timerId, segment, checks));
            findings.AddRange(PreOutageDeviations(timerId, segment, checks));
            findings.AddRange(UncheckedSegments(timerId, segment, checks, raceArrivals));
        }

        findings.AddRange(OutOfRangeTimes(timerId, events));
        findings.AddRange(SeqGap(timerId, events));
        return findings;
    }

    /// <summary>CLOCK_REGRESSION: raw clock goes back within a segment.</summary>
    private static IEnumerable<Finding> ClockRegressions(string timerId, IReadOnlyList<CorrectedEvent> events, RaceWindow window)
    {
        for (var i = 1; i < events.Count; i++)
        {
            var prev = events[i - 1];
            var cur = events[i];
            if (prev.Segment == cur.Segment && cur.Event.Clock < prev.Event.Clock
                && (window.Contains(prev.Event.Seq) || window.Contains(cur.Event.Seq)))
            {
                yield return new Finding(
                    FindingCode.ClockRegression,
                    Severity.Error,
                    timerId,
                    [prev.Event.Seq, cur.Event.Seq],
                    $"Timer {timerId} clock went back from {prev.Event.Clock:O} (seq {prev.Event.Seq}) to {cur.Event.Clock:O} "
                    + $"(seq {cur.Event.Seq}) without a power outage.");
            }
        }
    }

    /// <summary>TRUE_TIME_REGRESSION: corrected time goes back across segments.</summary>
    private static IEnumerable<Finding> TrueTimeRegressions(string timerId, IReadOnlyList<CorrectedEvent> events, RaceWindow window)
    {
        var known = events.Where(e => e.IsKnown).ToList();
        for (var i = 1; i < known.Count; i++)
        {
            var prev = known[i - 1];
            var cur = known[i];
            if (prev.Segment != cur.Segment && cur.TrueTime < prev.TrueTime
                && (window.Contains(prev.Event.Seq) || window.Contains(cur.Event.Seq)))
            {
                yield return new Finding(
                    FindingCode.TrueTimeRegression,
                    Severity.Error,
                    timerId,
                    [prev.Event.Seq, cur.Event.Seq],
                    $"Timer {timerId} corrected time went back from {prev.TrueTime:O} (seq {prev.Event.Seq}) to "
                    + $"{cur.TrueTime:O} (seq {cur.Event.Seq}).");
            }
        }
    }

    /// <summary>CHECK_MISMATCH: two checks in one segment imply offsets differing by more than the tolerance.</summary>
    private static IEnumerable<Finding> CheckMismatches(string timerId, int segment, IReadOnlyList<CorrectedEvent> checks)
    {
        for (var i = 1; i < checks.Count; i++)
        {
            var a = checks[i - 1].Event;
            var b = checks[i].Event;
            var offA = a.CheckOffset!.Value;
            var offB = b.CheckOffset!.Value;
            if ((offA - offB).Duration() > CheckMismatchTolerance)
            {
                yield return new Finding(
                    FindingCode.CheckMismatch,
                    Severity.Warning,
                    timerId,
                    [a.Seq, b.Seq],
                    Invariant($"Timer {timerId} clock checks in segment {segment} disagree: offset {Seconds(offA)} s (seq {a.Seq}) vs {Seconds(offB)} s (seq {b.Seq})."));
            }
        }
    }

    /// <summary>PRE_OUTAGE_DEVIATION: a check before the first outage says the clock was off (it is not applied, §4.1).</summary>
    private static IEnumerable<Finding> PreOutageDeviations(string timerId, int segment, IReadOnlyList<CorrectedEvent> checks)
    {
        if (segment != 0)
        {
            yield break;
        }

        foreach (var check in checks)
        {
            var off = check.Event.CheckOffset!.Value;
            if (off != TimeSpan.Zero)
            {
                yield return new Finding(
                    FindingCode.PreOutageDeviation,
                    Severity.Warning,
                    timerId,
                    [check.Event.Seq],
                    Invariant($"Timer {timerId} was {Seconds(off)} s off at check seq {check.Event.Seq} before any power outage; ")
                    + "an honest timer is exact until its first outage, so the check is not applied.");
            }
        }
    }

    /// <summary>UNCHECKED_SEGMENT: race arrivals sit in a post-outage segment that has no check yet.</summary>
    private static IEnumerable<Finding> UncheckedSegments(
        string timerId,
        int segment,
        IReadOnlyList<CorrectedEvent> checks,
        IReadOnlyList<CorrectedEvent> raceArrivals)
    {
        if (segment >= 1 && checks.Count == 0)
        {
            var seqs = raceArrivals.Where(a => a.Segment == segment).Select(a => a.Event.Seq).OrderBy(s => s).ToList();
            yield return new Finding(
                FindingCode.UncheckedSegment,
                Severity.Warning,
                timerId,
                seqs,
                $"Timer {timerId} has arrivals in segment {segment} (after power outage) with no clock check yet; "
                + "their true time is unknown and results are provisional.");
        }
    }

    /// <summary>VALUE_OUT_OF_RANGE: clock + offset leaves the date range; the event's time is treated as unknown (§4.0).</summary>
    private static IEnumerable<Finding> OutOfRangeTimes(string timerId, IReadOnlyList<CorrectedEvent> events) =>
        events.Where(e => e.IsOutOfRange).Select(e => new Finding(
            FindingCode.ValueOutOfRange,
            Severity.Warning,
            timerId,
            [e.Event.Seq],
            Invariant($"Timer {timerId} seq {e.Event.Seq}: clock {e.Event.Clock:O} shifted by {Seconds(e.Offset!.Value)} s ")
            + "leaves the representable date range; its true time is treated as unknown."));

    /// <summary>
    /// SEQ_GAP (info only, §5): missing seq numbers between the lowest and highest seq seen. The count is decimal
    /// because the span of two extreme seqs does not fit in a long (§4.0).
    /// </summary>
    private static IEnumerable<Finding> SeqGap(string timerId, IReadOnlyList<CorrectedEvent> events)
    {
        if (events.Count <= 1)
        {
            yield break;
        }

        var missing = new List<long>();
        decimal missingCount = 0;
        for (var i = 1; i < events.Count; i++)
        {
            var prevSeq = events[i - 1].Event.Seq;
            var curSeq = events[i].Event.Seq;
            missingCount += (decimal)curSeq - prevSeq - 1;
            for (var s = prevSeq + 1; s < curSeq && missing.Count < MaxSeqsInGapFinding; s++)
            {
                missing.Add(s);
            }
        }

        if (missingCount > 0)
        {
            yield return new Finding(
                FindingCode.SeqGap,
                Severity.Info,
                timerId,
                missing,
                Invariant($"Timer {timerId} has {missingCount} missing seq number(s) below {events[^1].Event.Seq}; ")
                + "events may still be in flight and results are provisional.");
        }
    }

    /// <summary>The part of a timer's history that belongs to one race: its seq range and its clock segments.</summary>
    private sealed record RaceWindow(long? Min, long? Max, IReadOnlySet<int> Segments)
    {
        public static RaceWindow Of(IReadOnlyList<CorrectedEvent> raceArrivals) => new(
            raceArrivals.Count > 0 ? raceArrivals.Min(a => a.Event.Seq) : null,
            raceArrivals.Count > 0 ? raceArrivals.Max(a => a.Event.Seq) : null,
            raceArrivals.Select(a => a.Segment).ToHashSet());

        public bool Contains(long seq) => Min is { } lo && Max is { } hi && seq >= lo && seq <= hi;
    }
}
