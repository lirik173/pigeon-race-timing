using static System.FormattableString;

namespace PigeonClub.Domain;

/// <summary>
/// The single pure computation behind both <c>/results</c> and <c>/audit</c> (SPEC §4, §5).
/// No clock, no I/O, no statics with state. The output does not depend on the order (or duplication)
/// of the input collections.
/// </summary>
public static class RaceCalculator
{
    public const decimal ImplausibleSpeedMPerMin = 2500m;
    private const int MaxSeqsInGapFinding = 50;
    private static readonly TimeSpan CheckMismatchTolerance = TimeSpan.FromSeconds(1);

    public static RaceReport Compute(
        Race race,
        IReadOnlyCollection<TimerEvent> timerEvents,
        IReadOnlyCollection<RingReplacement> replacements,
        IReadOnlyCollection<Conflict> conflicts)
    {
        ArgumentNullException.ThrowIfNull(race);
        var findings = new List<Finding>();

        // ---- 4.1 clock correction, per timer ----
        var corrected = Dedupe(timerEvents)
            .GroupBy(e => e.TimerId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => ClockCorrection.CorrectTimer(g), StringComparer.Ordinal);

        // ---- entries (first occurrence of a ring wins if the club listed it twice) ----
        var entries = new List<Entry>();
        var entryByRing = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var entry in race.Entries)
        {
            if (entryByRing.TryAdd(entry.Ring, entry))
            {
                entries.Add(entry);
            }
        }

        var loftIds = new HashSet<string>(entries.Select(e => e.LoftId), StringComparer.Ordinal);

        // ---- 4.2 identity ----
        var identity = new RingIdentity(replacements.Distinct());

        // ---- arrivals of this race ----
        var raceArrivals = corrected.Values
            .SelectMany(list => list)
            .Where(c => c.Event.Type == TimerEventType.Arrival
                        && string.Equals(c.Event.RaceId, race.RaceId, StringComparison.Ordinal))
            .OrderBy(c => c.Event.TimerId, StringComparer.Ordinal)
            .ThenBy(c => c.Event.Seq)
            .ToList();

        // ---- 4.3 safety net ----
        var loftFilterApplied = raceArrivals.Any(a => loftIds.Contains(a.Event.TimerId));

        var ignored = new List<IgnoredArrival>();
        var candidates = entries.ToDictionary(e => e.Ring, _ => new List<ArrivalEvidence>(), StringComparer.Ordinal);
        var pending = entries.ToDictionary(e => e.Ring, _ => new List<ArrivalEvidence>(), StringComparer.Ordinal);
        var notEnteredAfterRelease = new List<CorrectedEvent>();
        var ambiguous = new List<(CorrectedEvent Arrival, List<Entry> Entries)>();

        foreach (var arrival in raceArrivals)
        {
            var ring = arrival.Event.Ring ?? string.Empty;
            var evidence = Evidence(arrival, race.ReleaseAt, matchedRing: null);

            // 4.2 attribution
            Entry? entry;
            if (entryByRing.TryGetValue(ring, out var exact))
            {
                entry = exact;
            }
            else
            {
                var sameBird = entries.Where(e => identity.SameBird(e.Ring, ring)).ToList();
                if (sameBird.Count > 1)
                {
                    ignored.Add(new IgnoredArrival(IgnoreReason.AmbiguousRing, null, evidence));
                    ambiguous.Add((arrival, sameBird));
                    continue;
                }

                if (sameBird.Count == 0)
                {
                    ignored.Add(new IgnoredArrival(IgnoreReason.NotEntered, null, evidence));
                    if (arrival.TrueTime is { } t && t > race.ReleaseAt)
                    {
                        notEnteredAfterRelease.Add(arrival);
                    }

                    continue;
                }

                entry = sameBird[0];
                evidence = evidence with { MatchedRing = ring };
            }

            // 4.3 home loft
            if (loftFilterApplied && !string.Equals(arrival.Event.TimerId, entry.LoftId, StringComparison.Ordinal))
            {
                ignored.Add(new IgnoredArrival(IgnoreReason.ForeignLoft, entry.Ring, evidence));
                continue;
            }

            // 4.1 unknown clock → pending
            if (arrival.TrueTime is not { } trueTime)
            {
                ignored.Add(new IgnoredArrival(IgnoreReason.ClockUnknown, entry.Ring, evidence));
                pending[entry.Ring].Add(evidence);
                continue;
            }

            // 4.4 strictly after release
            if (trueTime <= race.ReleaseAt)
            {
                ignored.Add(new IgnoredArrival(IgnoreReason.BeforeRelease, entry.Ring, evidence));
                continue;
            }

            candidates[entry.Ring].Add(evidence);
        }

        // ---- 4.4 finish + 4.5 speed ----
        var entryReports = new List<EntryReport>();
        var ranked = new List<(string Ring, decimal Speed)>();
        var missingDistanceLofts = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            var finish = candidates[entry.Ring]
                .OrderBy(c => c.TrueTime)
                .ThenBy(c => c.TimerId, StringComparer.Ordinal)
                .ThenBy(c => c.Seq)
                .FirstOrDefault();

            foreach (var other in candidates[entry.Ring].Where(c => !ReferenceEquals(c, finish)))
            {
                ignored.Add(new IgnoredArrival(IgnoreReason.ReEntry, entry.Ring, other));
            }

            decimal? distance = race.DistancesM.TryGetValue(entry.LoftId, out var d) ? d : null;
            var pendingList = pending[entry.Ring];

            if (distance is not { } dist || dist <= 0)
            {
                missingDistanceLofts.Add(entry.LoftId);
                entryReports.Add(new EntryReport(entry.Ring, entry.LoftId, EntryStatus.NoDistance, distance, finish, pendingList));
                continue;
            }

            if (finish is null)
            {
                var status = pendingList.Count > 0 ? EntryStatus.PendingClock : EntryStatus.NotArrived;
                entryReports.Add(new EntryReport(entry.Ring, entry.LoftId, status, dist, null, pendingList));
                continue;
            }

            var speed = dist * 60m / finish.FlightSeconds!.Value;
            var rounded = Math.Round(speed, 2, MidpointRounding.AwayFromZero);
            finish = finish with { SpeedMPerMin = rounded };
            ranked.Add((entry.Ring, speed));
            entryReports.Add(new EntryReport(entry.Ring, entry.LoftId, EntryStatus.Finished, dist, finish, pendingList));

            if (speed > ImplausibleSpeedMPerMin)
            {
                findings.Add(new Finding(
                    FindingCode.ImplausibleSpeed,
                    Severity.Warning,
                    finish.TimerId,
                    [finish.Seq],
                    Invariant($"Bird {entry.Ring} flew {rounded} m/min, above the plausible maximum of {ImplausibleSpeedMPerMin} m/min.")));
            }
        }

        var results = ranked
            .OrderByDescending(r => r.Speed)
            .ThenBy(r => r.Ring, StringComparer.Ordinal)
            .Select(r => new RaceResult(r.Ring, Math.Round(r.Speed, 2, MidpointRounding.AwayFromZero)))
            .ToList();

        // ---- findings ----
        foreach (var loft in missingDistanceLofts)
        {
            findings.Add(new Finding(
                FindingCode.MissingDistance,
                Severity.Warning,
                null,
                [],
                $"Race has no positive distance for loft {loft}; its birds cannot be ranked."));
        }

        foreach (var (arrival, sameBird) in ambiguous)
        {
            findings.Add(new Finding(
                FindingCode.AmbiguousRing,
                Severity.Warning,
                arrival.Event.TimerId,
                [arrival.Event.Seq],
                $"Ring {arrival.Event.Ring} is linked by ring replacements to several entries "
                + $"({string.Join(", ", sameBird.Select(e => e.Ring).OrderBy(r => r, StringComparer.Ordinal))}); arrival ignored."));
        }

        var statusByRing = entryReports.ToDictionary(e => e.Ring, e => e.Status, StringComparer.Ordinal);
        foreach (var group in notEnteredAfterRelease
                     .Where(a => entries.Any(e => string.Equals(e.LoftId, a.Event.TimerId, StringComparison.Ordinal)
                                                  && statusByRing[e.Ring] == EntryStatus.NotArrived))
                     .GroupBy(a => (a.Event.TimerId, Ring: a.Event.Ring ?? string.Empty)))
        {
            var missing = entries
                .Where(e => string.Equals(e.LoftId, group.Key.TimerId, StringComparison.Ordinal)
                            && statusByRing[e.Ring] == EntryStatus.NotArrived)
                .Select(e => e.Ring)
                .OrderBy(r => r, StringComparer.Ordinal);
            findings.Add(new Finding(
                FindingCode.UnknownRingAtLoft,
                Severity.Info,
                group.Key.TimerId,
                group.Select(a => a.Event.Seq).OrderBy(s => s).ToList(),
                $"Un-entered ring {group.Key.Ring} arrived after release at loft {group.Key.TimerId}, whose entered bird(s) "
                + $"{string.Join(", ", missing)} never arrived. Possible unreported ring replacement."));
        }

        var raceTimers = new SortedSet<string>(raceArrivals.Select(a => a.Event.TimerId), StringComparer.Ordinal);
        var relevantTimers = new SortedSet<string>(raceTimers, StringComparer.Ordinal);
        relevantTimers.UnionWith(loftIds.Where(corrected.ContainsKey));

        foreach (var timerId in relevantTimers)
        {
            var events = corrected[timerId];
            var mine = raceArrivals.Where(a => a.Event.TimerId == timerId).ToList();
            TimerFindings(timerId, events, mine, findings);
        }

        foreach (var group in conflicts
                     .Where(c => (c.Kind == "timer" && c.TimerId is not null && relevantTimers.Contains(c.TimerId))
                                 || (c.Kind == "race" && c.RaceId == race.RaceId))
                     .GroupBy(c => (c.Kind, c.Key, c.TimerId, c.Seq)))
        {
            var (kind, key, timerId, seq) = group.Key;
            findings.Add(new Finding(
                FindingCode.ConflictingDuplicate,
                Severity.Warning,
                timerId,
                seq is { } s ? [s] : [],
                kind == "race"
                    ? $"Race {race.RaceId} was re-sent with a different payload; the first version is used."
                    : $"Timer {timerId} re-sent seq {seq} with a different payload; the first version is used."));
        }

        return new RaceReport(
            race.RaceId,
            race.ReleaseAt,
            loftFilterApplied,
            results,
            entryReports,
            ignored
                .OrderBy(i => i.Arrival.TimerId, StringComparer.Ordinal)
                .ThenBy(i => i.Arrival.Seq)
                .ToList(),
            findings
                .Distinct(FindingComparer.Instance)
                .OrderBy(f => f.Code, StringComparer.Ordinal)
                .ThenBy(f => f.TimerId ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(f => f.Seqs.Count > 0 ? f.Seqs[0] : long.MinValue)
                .ThenBy(f => f.Message, StringComparer.Ordinal)
                .ToList());
    }

    /// <summary>
    /// Removes duplicate timer events by <c>(timer_id, seq)</c>. If copies differ (should not happen after the
    /// store's first-write-wins), a deterministic one is kept so the result is still order-independent.
    /// </summary>
    public static IEnumerable<TimerEvent> Dedupe(IEnumerable<TimerEvent> events) =>
        events
            .GroupBy(e => (e.TimerId, e.Seq))
            .Select(g => g
                .OrderBy(e => e.Type)
                .ThenBy(e => e.Clock)
                .ThenBy(e => e.RaceId ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(e => e.Ring ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(e => e.TrueTime ?? DateTimeOffset.MinValue)
                .First());

    private static ArrivalEvidence Evidence(CorrectedEvent arrival, DateTimeOffset releaseAt, string? matchedRing)
    {
        var trueTime = arrival.TrueTime;
        return new ArrivalEvidence(
            arrival.Event.TimerId,
            arrival.Event.Seq,
            arrival.Event.Ring ?? string.Empty,
            arrival.Event.Clock,
            arrival.Segment,
            arrival.Offset is { } o ? Seconds(o) : null,
            arrival.ClockCheckSeq,
            trueTime,
            trueTime is { } t ? Seconds(t - releaseAt) : null,
            null,
            matchedRing);
    }

    private static decimal Seconds(TimeSpan span) => span.Ticks / (decimal)TimeSpan.TicksPerSecond;

    private static void TimerFindings(
        string timerId,
        IReadOnlyList<CorrectedEvent> events,
        IReadOnlyList<CorrectedEvent> raceArrivals,
        List<Finding> findings)
    {
        long? windowMin = raceArrivals.Count > 0 ? raceArrivals.Min(a => a.Event.Seq) : null;
        long? windowMax = raceArrivals.Count > 0 ? raceArrivals.Max(a => a.Event.Seq) : null;
        bool InWindow(long seq) => windowMin is { } lo && windowMax is { } hi && seq >= lo && seq <= hi;
        var raceSegments = raceArrivals.Select(a => a.Segment).ToHashSet();

        // CLOCK_REGRESSION: raw clock goes back within a segment.
        for (var i = 1; i < events.Count; i++)
        {
            var prev = events[i - 1];
            var cur = events[i];
            if (prev.Segment == cur.Segment && cur.Event.Clock < prev.Event.Clock
                && (InWindow(prev.Event.Seq) || InWindow(cur.Event.Seq)))
            {
                findings.Add(new Finding(
                    FindingCode.ClockRegression,
                    Severity.Error,
                    timerId,
                    [prev.Event.Seq, cur.Event.Seq],
                    $"Timer {timerId} clock went back from {prev.Event.Clock:O} (seq {prev.Event.Seq}) to {cur.Event.Clock:O} "
                    + $"(seq {cur.Event.Seq}) without a power outage."));
            }
        }

        // TRUE_TIME_REGRESSION: corrected time goes back across segments.
        var known = events.Where(e => e.IsKnown).ToList();
        for (var i = 1; i < known.Count; i++)
        {
            var prev = known[i - 1];
            var cur = known[i];
            if (prev.Segment != cur.Segment && cur.TrueTime < prev.TrueTime
                && (InWindow(prev.Event.Seq) || InWindow(cur.Event.Seq)))
            {
                findings.Add(new Finding(
                    FindingCode.TrueTimeRegression,
                    Severity.Error,
                    timerId,
                    [prev.Event.Seq, cur.Event.Seq],
                    $"Timer {timerId} corrected time went back from {prev.TrueTime:O} (seq {prev.Event.Seq}) to "
                    + $"{cur.TrueTime:O} (seq {cur.Event.Seq})."));
            }
        }

        foreach (var segmentGroup in events.GroupBy(e => e.Segment).Where(g => raceSegments.Contains(g.Key)))
        {
            var segment = segmentGroup.Key;
            var checks = segmentGroup.Where(e => e.Event.Type == TimerEventType.ClockCheck && e.Event.TrueTime is not null).ToList();

            // CHECK_MISMATCH
            for (var i = 1; i < checks.Count; i++)
            {
                var a = checks[i - 1].Event;
                var b = checks[i].Event;
                var offA = a.TrueTime!.Value - a.Clock;
                var offB = b.TrueTime!.Value - b.Clock;
                if ((offA - offB).Duration() > CheckMismatchTolerance)
                {
                    findings.Add(new Finding(
                        FindingCode.CheckMismatch,
                        Severity.Warning,
                        timerId,
                        [a.Seq, b.Seq],
                        Invariant($"Timer {timerId} clock checks in segment {segment} disagree: offset {Seconds(offA)} s (seq {a.Seq}) vs {Seconds(offB)} s (seq {b.Seq}).")));
                }
            }

            // PRE_OUTAGE_DEVIATION
            if (segment == 0)
            {
                foreach (var check in checks)
                {
                    var off = check.Event.TrueTime!.Value - check.Event.Clock;
                    if (off != TimeSpan.Zero)
                    {
                        findings.Add(new Finding(
                            FindingCode.PreOutageDeviation,
                            Severity.Warning,
                            timerId,
                            [check.Event.Seq],
                            Invariant($"Timer {timerId} was {Seconds(off)} s off at check seq {check.Event.Seq} before any power outage; ")
                            + "an honest timer is exact until its first outage."));
                    }
                }
            }

            // UNCHECKED_SEGMENT
            if (segment >= 1 && checks.Count == 0)
            {
                var seqs = raceArrivals.Where(a => a.Segment == segment).Select(a => a.Event.Seq).OrderBy(s => s).ToList();
                findings.Add(new Finding(
                    FindingCode.UncheckedSegment,
                    Severity.Warning,
                    timerId,
                    seqs,
                    $"Timer {timerId} has arrivals in segment {segment} (after power outage) with no clock check yet; "
                    + "their true time is unknown and results are provisional."));
            }
        }

        // SEQ_GAP: missing seq numbers between the lowest and highest seq seen.
        if (events.Count > 1)
        {
            var missing = new List<long>();
            long missingCount = 0;
            for (var i = 1; i < events.Count; i++)
            {
                for (var s = events[i - 1].Event.Seq + 1; s < events[i].Event.Seq; s++)
                {
                    missingCount++;
                    if (missing.Count < MaxSeqsInGapFinding)
                    {
                        missing.Add(s);
                    }
                    else
                    {
                        missingCount += events[i].Event.Seq - s - 1;
                        break;
                    }
                }
            }

            if (missingCount > 0)
            {
                findings.Add(new Finding(
                    FindingCode.SeqGap,
                    Severity.Warning,
                    timerId,
                    missing,
                    $"Timer {timerId} has {missingCount} missing seq number(s) below {events[^1].Event.Seq}; "
                    + "events may still be in flight and results are provisional."));
            }
        }
    }

    private sealed class FindingComparer : IEqualityComparer<Finding>
    {
        public static readonly FindingComparer Instance = new();

        public bool Equals(Finding? x, Finding? y) =>
            x is not null && y is not null
            && x.Code == y.Code && x.TimerId == y.TimerId && x.Message == y.Message && x.Seqs.SequenceEqual(y.Seqs);

        public int GetHashCode(Finding obj) => HashCode.Combine(obj.Code, obj.TimerId, obj.Message);
    }
}
