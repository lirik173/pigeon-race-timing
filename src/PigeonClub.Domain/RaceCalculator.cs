using static PigeonClub.Domain.TimeMath;

namespace PigeonClub.Domain;

/// <summary>
/// The single pure computation behind both <c>/results</c> and <c>/audit</c> (SPEC §4, §5).
/// No clock, no I/O, no statics with state. The output does not depend on the order (or duplication)
/// of the input collections, and no input makes it throw (SPEC §4.0).
/// </summary>
public static class RaceCalculator
{
    /// <param name="timerEvents">
    /// The full history of every timer that sent an arrival for the race and of every timer whose id equals one of
    /// the race's loft ids: the history decides clock segments (§4.1), and the mere existence of a timer named like a
    /// loft decides that loft's home timer (§4.3).
    /// </param>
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

        var (entries, entryByRing) = DistinctEntries(race);
        var raceArrivals = ArrivalsOf(race.RaceId, corrected);
        var arrivals = ClassifyArrivals(race, raceArrivals, entries, entryByRing, new RingIdentity(replacements.Distinct()), corrected);
        var outcomes = entries.Select(entry => JudgeEntry(entry, race, arrivals, corrected)).ToList();
        var entryReports = outcomes.Select(o => o.Report).ToList();
        var ignored = arrivals.Ignored.Concat(outcomes.SelectMany(o => o.ReEntries));
        var ranked = outcomes.Where(o => o.Speed is not null).Select(o => (o.Report, Speed: o.Speed!.Value)).ToList();

        findings.AddRange(RaceFindings.MissingDistances(entryReports));
        findings.AddRange(RaceFindings.SpeedsOutOfRange(entryReports));
        findings.AddRange(RaceFindings.ImplausibleSpeeds(ranked));
        findings.AddRange(RaceFindings.AmbiguousRings(arrivals.Ambiguous));
        findings.AddRange(RaceFindings.UnknownRingsAtLoft(arrivals.NotEnteredAfterRelease, entryReports));

        var relevantTimers = new SortedSet<string>(raceArrivals.Select(a => a.Event.TimerId), StringComparer.Ordinal);
        relevantTimers.UnionWith(entries.Select(e => e.LoftId).Where(corrected.ContainsKey));
        foreach (var timerId in relevantTimers)
        {
            var mine = raceArrivals.Where(a => a.Event.TimerId == timerId).ToList();
            findings.AddRange(TimerIntegrityFindings.For(timerId, corrected[timerId], mine));
        }

        findings.AddRange(RaceFindings.ConflictingDuplicates(race.RaceId, conflicts, relevantTimers));

        return new RaceReport(
            race.RaceId,
            race.ReleaseAt,
            Rank(ranked.Select(r => (r.Report.Ring, r.Speed))),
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

    /// <summary>The first occurrence of a ring wins if the club listed it twice.</summary>
    private static (IReadOnlyList<Entry> Entries, Dictionary<string, Entry> ByRing) DistinctEntries(Race race)
    {
        var entries = new List<Entry>();
        var byRing = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var entry in race.Entries)
        {
            if (byRing.TryAdd(entry.Ring, entry))
            {
                entries.Add(entry);
            }
        }

        return (entries, byRing);
    }

    private static List<CorrectedEvent> ArrivalsOf(string raceId, Dictionary<string, IReadOnlyList<CorrectedEvent>> corrected) =>
        corrected.Values
            .SelectMany(list => list)
            .Where(c => c.Event.Type == TimerEventType.Arrival
                        && string.Equals(c.Event.RaceId, raceId, StringComparison.Ordinal))
            .OrderBy(c => c.Event.TimerId, StringComparer.Ordinal)
            .ThenBy(c => c.Event.Seq)
            .ToList();

    /// <summary>§4.3 (rev 2), decided per entry: a timer named like the loft exists in the store → it is the home timer.</summary>
    private static bool HomeTimerKnown(Entry entry, Dictionary<string, IReadOnlyList<CorrectedEvent>> corrected) =>
        corrected.ContainsKey(entry.LoftId);

    /// <summary>
    /// §4.3 home loft (revision 3): with a known home timer every other timer is foreign; without one, only a timer
    /// named like the loft of another entry of the race is provably foreign.
    /// </summary>
    private static bool IsForeignLoft(
        string timerId,
        Entry entry,
        Race race,
        Dictionary<string, IReadOnlyList<CorrectedEvent>> corrected)
    {
        if (string.Equals(timerId, entry.LoftId, StringComparison.Ordinal))
        {
            return false;
        }

        return HomeTimerKnown(entry, corrected)
               || race.Entries.Any(other => string.Equals(other.LoftId, timerId, StringComparison.Ordinal));
    }

    /// <summary>
    /// §4.2 attribution: the entry with exactly this ring, otherwise every entry whose ring is the same bird.
    /// More than one result means the ring is ambiguous; none means the bird was not entered.
    /// </summary>
    private static IReadOnlyList<Entry> EntriesOfBird(string ring, IReadOnlyList<Entry> entries, Dictionary<string, Entry> entryByRing, RingIdentity identity) =>
        entryByRing.TryGetValue(ring, out var exact)
            ? [exact]
            : entries.Where(e => identity.SameBird(e.Ring, ring)).ToList();

    /// <summary>Sorts every arrival of the race into a finish candidate, an unknown-time candidate, or an ignored arrival.</summary>
    private static ArrivalClassification ClassifyArrivals(
        Race race,
        IReadOnlyList<CorrectedEvent> raceArrivals,
        IReadOnlyList<Entry> entries,
        Dictionary<string, Entry> entryByRing,
        RingIdentity identity,
        Dictionary<string, IReadOnlyList<CorrectedEvent>> corrected)
    {
        var result = new ArrivalClassification(
            entries.ToDictionary(e => e.Ring, _ => new List<ArrivalEvidence>(), StringComparer.Ordinal),
            entries.ToDictionary(e => e.Ring, _ => new List<ArrivalEvidence>(), StringComparer.Ordinal),
            [],
            [],
            []);

        foreach (var arrival in raceArrivals)
        {
            var ring = arrival.Event.Ring ?? string.Empty;
            var evidence = Evidence(arrival, race.ReleaseAt);

            var sameBird = EntriesOfBird(ring, entries, entryByRing, identity);
            if (sameBird.Count > 1)
            {
                result.Ignored.Add(new IgnoredArrival(IgnoreReason.AmbiguousRing, null, evidence));
                result.Ambiguous.Add((arrival, sameBird));
                continue;
            }

            if (sameBird.Count == 0)
            {
                result.Ignored.Add(new IgnoredArrival(IgnoreReason.NotEntered, null, evidence));
                if (arrival.TrueTime is { } t && t > race.ReleaseAt)
                {
                    result.NotEnteredAfterRelease.Add(arrival);
                }

                continue;
            }

            var entry = sameBird[0];
            if (!string.Equals(entry.Ring, ring, StringComparison.Ordinal))
            {
                evidence = evidence with { MatchedRing = ring };
            }

            if (IsForeignLoft(arrival.Event.TimerId, entry, race, corrected))
            {
                result.Ignored.Add(new IgnoredArrival(IgnoreReason.ForeignLoft, entry.Ring, evidence));
                continue;
            }

            // 4.1 unknown clock → pending
            if (arrival.TrueTime is not { } trueTime)
            {
                result.Ignored.Add(new IgnoredArrival(IgnoreReason.ClockUnknown, entry.Ring, evidence));
                result.Pending[entry.Ring].Add(evidence);
                continue;
            }

            // 4.4 strictly after release
            if (trueTime <= race.ReleaseAt)
            {
                result.Ignored.Add(new IgnoredArrival(IgnoreReason.BeforeRelease, entry.Ring, evidence));
                continue;
            }

            result.Candidates[entry.Ring].Add(evidence);
        }

        return result;
    }

    /// <summary>
    /// §4.4 finish and §4.5 speed for one entry. The report's status says whether it is ranked; re-entries are
    /// returned for the ignored list.
    /// </summary>
    private static EntryOutcome JudgeEntry(
        Entry entry,
        Race race,
        ArrivalClassification arrivals,
        Dictionary<string, IReadOnlyList<CorrectedEvent>> corrected)
    {
        var candidates = arrivals.Candidates[entry.Ring];
        var pending = arrivals.Pending[entry.Ring];
        var finish = Finish(candidates);
        var reEntries = ReEntries(entry, candidates, finish);
        var report = new EntryReport(
            entry.Ring,
            entry.LoftId,
            HomeTimerKnown(entry, corrected),
            EntryStatus.NoDistance,
            race.DistancesM.TryGetValue(entry.LoftId, out var d) ? d : null,
            finish,
            pending);

        if (report.DistanceM is not { } distance || distance <= 0)
        {
            return new EntryOutcome(report, null, reEntries);
        }

        if (finish is null)
        {
            return new EntryOutcome(report with { Status = StatusWithoutFinish(pending, corrected, race.ReleaseAt) }, null, reEntries);
        }

        if (!IsFinal(finish, pending, corrected, race.ReleaseAt))
        {
            return new EntryOutcome(report with { Status = EntryStatus.PendingClock }, null, reEntries);
        }

        // §4.0: a speed outside the decimal range leaves the loft without a usable distance (status stays no_distance).
        if (!SpeedRule.TryMetresPerMinute(distance, finish.FlightSeconds!.Value, out var speed))
        {
            return new EntryOutcome(report, null, reEntries);
        }

        var finished = report with
        {
            Status = EntryStatus.Finished,
            Finish = finish with { SpeedMPerMin = SpeedRule.Round(speed) },
        };
        return new EntryOutcome(finished, speed, reEntries);
    }

    /// <summary>§4.4: the earliest candidate by true time (all candidates have a known time after release).</summary>
    private static ArrivalEvidence? Finish(IEnumerable<ArrivalEvidence> candidates) =>
        candidates
            .OrderBy(c => c.TrueTime)
            .ThenBy(c => c.TimerId, StringComparer.Ordinal)
            .ThenBy(c => c.Seq)
            .FirstOrDefault();

    /// <summary>§4.4: every candidate other than the finish is a re-entry.</summary>
    private static List<IgnoredArrival> ReEntries(Entry entry, IEnumerable<ArrivalEvidence> candidates, ArrivalEvidence? finish) =>
        candidates
            .Where(c => !ReferenceEquals(c, finish))
            .Select(c => new IgnoredArrival(IgnoreReason.ReEntry, entry.Ring, c))
            .ToList();

    /// <summary>§4.4 pending guard: the finish is final only when every unknown-time candidate is provably irrelevant.</summary>
    private static bool IsFinal(
        ArrivalEvidence finish,
        IEnumerable<ArrivalEvidence> pending,
        Dictionary<string, IReadOnlyList<CorrectedEvent>> corrected,
        DateTimeOffset releaseAt) =>
        pending.All(unknown => IsProvablyIrrelevant(unknown, finish, corrected[unknown.TimerId], releaseAt));

    /// <summary>§4.4 (revision 3): with no finish, the bird has not arrived unless an unknown-time candidate may still be one.</summary>
    private static EntryStatus StatusWithoutFinish(
        IEnumerable<ArrivalEvidence> pending,
        Dictionary<string, IReadOnlyList<CorrectedEvent>> corrected,
        DateTimeOffset releaseAt) =>
        pending.All(unknown => IsProvablyPreRelease(unknown, corrected[unknown.TimerId], releaseAt))
            ? EntryStatus.NotArrived
            : EntryStatus.PendingClock;

    /// <summary>§4.5: sorted by unrounded speed descending, ties by ring (ordinal) ascending.</summary>
    private static List<RaceResult> Rank(IEnumerable<(string Ring, decimal Speed)> ranked) =>
        ranked
            .OrderByDescending(r => r.Speed)
            .ThenBy(r => r.Ring, StringComparer.Ordinal)
            .Select(r => new RaceResult(r.Ring, SpeedRule.Round(r.Speed)))
            .ToList();

    private static ArrivalEvidence Evidence(CorrectedEvent arrival, DateTimeOffset releaseAt)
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
            null);
    }

    /// <summary>
    /// SPEC §4.4 pending guard (revision 3): an arrival with unknown true time may be the real first entry. It is
    /// provably not when it is provably pre-release or provably a re-entry. Both clauses read only the history of the
    /// unknown arrival's own timer, whichever timer the finish is on, because only within one timer does seq order
    /// imply real-time order.
    /// </summary>
    private static bool IsProvablyIrrelevant(
        ArrivalEvidence unknown,
        ArrivalEvidence finish,
        IReadOnlyList<CorrectedEvent> unknownTimerHistory,
        DateTimeOffset releaseAt) =>
        IsProvablyPreRelease(unknown, unknownTimerHistory, releaseAt)
        || IsProvablyReEntry(unknown, finish, unknownTimerHistory);

    /// <summary>§4.4 clause (a): an event of the same timer with higher seq has a known true time at or before release.</summary>
    private static bool IsProvablyPreRelease(
        ArrivalEvidence unknown,
        IReadOnlyList<CorrectedEvent> unknownTimerHistory,
        DateTimeOffset releaseAt) =>
        unknownTimerHistory.Any(e => e.Event.Seq > unknown.Seq && e.TrueTime is { } t && t <= releaseAt);

    /// <summary>
    /// §4.4 clause (b): an event of the same timer with lower seq has a known true time at or after the finish
    /// (the finish itself qualifies when it is on that timer, since it is part of the timer's history).
    /// </summary>
    private static bool IsProvablyReEntry(
        ArrivalEvidence unknown,
        ArrivalEvidence finish,
        IReadOnlyList<CorrectedEvent> unknownTimerHistory) =>
        unknownTimerHistory.Any(e => e.Event.Seq < unknown.Seq && e.TrueTime is { } t && t >= finish.TrueTime);

    /// <summary>
    /// One entry judged by §4.4/§4.5: its report, the unrounded speed when it is ranked (§4.5 sorts by it), and the
    /// candidates that became re-entries.
    /// </summary>
    private sealed record EntryOutcome(EntryReport Report, decimal? Speed, IReadOnlyList<IgnoredArrival> ReEntries);

    /// <summary>Per entry ring: finish candidates (known time, after release) and unknown-time candidates.</summary>
    private sealed record ArrivalClassification(
        Dictionary<string, List<ArrivalEvidence>> Candidates,
        Dictionary<string, List<ArrivalEvidence>> Pending,
        List<IgnoredArrival> Ignored,
        List<CorrectedEvent> NotEnteredAfterRelease,
        List<(CorrectedEvent Arrival, IReadOnlyList<Entry> Entries)> Ambiguous);

    private sealed class FindingComparer : IEqualityComparer<Finding>
    {
        public static readonly FindingComparer Instance = new();

        public bool Equals(Finding? x, Finding? y) =>
            x is not null && y is not null
            && x.Code == y.Code && x.TimerId == y.TimerId && x.Message == y.Message && x.Seqs.SequenceEqual(y.Seqs);

        public int GetHashCode(Finding obj) => HashCode.Combine(obj.Code, obj.TimerId, obj.Message);
    }
}
