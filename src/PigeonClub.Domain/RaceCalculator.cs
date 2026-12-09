using static System.FormattableString;
using static PigeonClub.Domain.TimeMath;

namespace PigeonClub.Domain;

/// <summary>
/// The single pure computation behind both <c>/results</c> and <c>/audit</c> (SPEC §4, §5).
/// No clock, no I/O, no statics with state. The output does not depend on the order (or duplication)
/// of the input collections, and no input makes it throw (SPEC §4.0).
/// </summary>
public static class RaceCalculator
{
    public const decimal ImplausibleSpeedMPerMin = 2500m;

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
        var ignored = arrivals.Ignored;

        var (entryReports, ranked, missingDistanceLofts) = BuildEntryReports(race, entries, arrivals, corrected, ignored, findings);

        findings.AddRange(RaceFindings.MissingDistances(missingDistanceLofts));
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
            Rank(ranked),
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

            // 4.3 home loft
            if (HomeTimerKnown(entry, corrected) && !string.Equals(arrival.Event.TimerId, entry.LoftId, StringComparison.Ordinal))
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
    /// §4.4 finish and §4.5 speed per entry. Adds re-entries to <paramref name="ignored"/> and speed findings to
    /// <paramref name="findings"/>.
    /// </summary>
    private static (List<EntryReport> Reports, List<(string Ring, decimal Speed)> Ranked, SortedSet<string> MissingDistanceLofts) BuildEntryReports(
        Race race,
        IReadOnlyList<Entry> entries,
        ArrivalClassification arrivals,
        Dictionary<string, IReadOnlyList<CorrectedEvent>> corrected,
        List<IgnoredArrival> ignored,
        List<Finding> findings)
    {
        var entryReports = new List<EntryReport>();
        var ranked = new List<(string Ring, decimal Speed)>();
        var missingDistanceLofts = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            var candidates = arrivals.Candidates[entry.Ring];
            var finish = candidates
                .OrderBy(c => c.TrueTime)
                .ThenBy(c => c.TimerId, StringComparer.Ordinal)
                .ThenBy(c => c.Seq)
                .FirstOrDefault();

            // Compared with the finish instance before the speed is added to it (`with` below makes a new one).
            foreach (var other in candidates.Where(c => !ReferenceEquals(c, finish)))
            {
                ignored.Add(new IgnoredArrival(IgnoreReason.ReEntry, entry.Ring, other));
            }

            decimal? distance = race.DistancesM.TryGetValue(entry.LoftId, out var d) ? d : null;
            var pendingList = arrivals.Pending[entry.Ring];
            var home = HomeTimerKnown(entry, corrected);

            if (distance is not { } dist || dist <= 0)
            {
                missingDistanceLofts.Add(entry.LoftId);
                entryReports.Add(new EntryReport(entry.Ring, entry.LoftId, home, EntryStatus.NoDistance, distance, finish, pendingList));
                continue;
            }

            if (finish is null)
            {
                var status = pendingList.Count > 0 ? EntryStatus.PendingClock : EntryStatus.NotArrived;
                entryReports.Add(new EntryReport(entry.Ring, entry.LoftId, home, status, dist, null, pendingList));
                continue;
            }

            if (!pendingList.All(unknown => IsProvablyIrrelevant(unknown, finish, corrected[finish.TimerId], race.ReleaseAt)))
            {
                entryReports.Add(new EntryReport(entry.Ring, entry.LoftId, home, EntryStatus.PendingClock, dist, finish, pendingList));
                continue;
            }

            if (!SpeedRule.TryMetresPerMinute(dist, finish.FlightSeconds!.Value, out var speed))
            {
                entryReports.Add(new EntryReport(entry.Ring, entry.LoftId, home, EntryStatus.NoDistance, distance, finish, pendingList));
                findings.Add(new Finding(
                    FindingCode.ValueOutOfRange,
                    Severity.Warning,
                    finish.TimerId,
                    [finish.Seq],
                    Invariant($"Speed of bird {entry.Ring} over {dist} m in {finish.FlightSeconds} s exceeds the decimal range; ")
                    + $"loft {entry.LoftId} is treated as having no distance."));
                continue;
            }

            var rounded = SpeedRule.Round(speed);
            finish = finish with { SpeedMPerMin = rounded };
            ranked.Add((entry.Ring, speed));
            entryReports.Add(new EntryReport(entry.Ring, entry.LoftId, home, EntryStatus.Finished, dist, finish, pendingList));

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

        return (entryReports, ranked, missingDistanceLofts);
    }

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
    /// SPEC §4.4 pending guard: an arrival with unknown true time may be the real first entry. It is provably not,
    /// only if it is on the finish's timer and either a later re-entry (higher seq), or followed (by seq) by a
    /// known-time event of that timer at or before release — then it happened before release too.
    /// </summary>
    private static bool IsProvablyIrrelevant(
        ArrivalEvidence unknown,
        ArrivalEvidence finish,
        IReadOnlyList<CorrectedEvent> finishTimerHistory,
        DateTimeOffset releaseAt)
    {
        if (!string.Equals(unknown.TimerId, finish.TimerId, StringComparison.Ordinal))
        {
            return false;
        }

        return unknown.Seq > finish.Seq
               || finishTimerHistory.Any(e => e.Event.Seq > unknown.Seq && e.TrueTime is { } t && t <= releaseAt);
    }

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
