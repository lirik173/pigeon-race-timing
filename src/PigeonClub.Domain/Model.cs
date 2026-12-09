namespace PigeonClub.Domain;

// ---------- Inputs (already parsed and validated by the API) ----------

/// <summary>A bird entered into a race with the ring it wore at entry time.</summary>
public sealed record Entry(string Ring, string LoftId);

/// <summary>The <c>race</c> event. Timestamps are compared as instants (UTC).</summary>
public sealed record Race(
    string RaceId,
    DateTimeOffset ReleaseAt,
    IReadOnlyList<Entry> Entries,
    IReadOnlyDictionary<string, decimal> DistancesM);

public enum TimerEventType
{
    Arrival,
    PowerOn,
    ClockCheck,
}

/// <summary>
/// Any event sent by a loft timer. <see cref="RaceId"/> and <see cref="Ring"/> are set for arrivals only,
/// <see cref="TrueTime"/> for clock checks only. An arrival without a race id (a visit outside any race) is kept for
/// the timer's history and never counts for a race.
/// </summary>
public sealed record TimerEvent(
    TimerEventType Type,
    string TimerId,
    long Seq,
    DateTimeOffset Clock,
    string? RaceId = null,
    string? Ring = null,
    DateTimeOffset? TrueTime = null)
{
    public static TimerEvent Arrival(string timerId, long seq, DateTimeOffset clock, string? raceId, string ring) =>
        new(TimerEventType.Arrival, timerId, seq, clock, raceId, ring);

    public static TimerEvent PowerOn(string timerId, long seq, DateTimeOffset clock) =>
        new(TimerEventType.PowerOn, timerId, seq, clock);

    public static TimerEvent ClockCheck(string timerId, long seq, DateTimeOffset clock, DateTimeOffset trueTime) =>
        new(TimerEventType.ClockCheck, timerId, seq, clock, TrueTime: trueTime);

    /// <summary>For a clock check: true_time − clock, the offset it reports (SPEC §4.1).</summary>
    public TimeSpan? CheckOffset => TrueTime is { } t ? t - Clock : null;
}

/// <summary>The <c>ring_replaced</c> event. Treated as an undirected identity edge.</summary>
public sealed record RingReplacement(string OldRing, string NewRing);

/// <summary>
/// A re-sent event whose dedupe key was already stored with a different payload (first write won).
/// <see cref="Kind"/> is one of <see cref="ConflictKind"/>.
/// </summary>
public sealed record Conflict(string Kind, string Key, string? TimerId = null, long? Seq = null, string? RaceId = null)
{
    /// <summary>A conflict is reported for a race when it is about the race itself or about one of its timers.</summary>
    public bool Concerns(string raceId, IReadOnlySet<string> timerIds) =>
        (Kind == ConflictKind.Race && RaceId == raceId)
        || (Kind == ConflictKind.Timer && TimerId is not null && timerIds.Contains(TimerId));
}

/// <summary>Stored as text in <c>event_conflicts.kind</c>; the values are part of the store's data.</summary>
public static class ConflictKind
{
    public const string Timer = "timer";
    public const string Race = "race";
    public const string RingReplaced = "ring_replaced";
}

// ---------- Output: one report; /results is a projection of it ----------

public enum EntryStatus
{
    Finished,
    PendingClock,
    NotArrived,
    NoDistance,
}

public static class IgnoreReason
{
    public const string BeforeRelease = "before_release";
    public const string ReEntry = "re_entry";
    public const string NotEntered = "not_entered";
    public const string ForeignLoft = "foreign_loft";
    public const string ClockUnknown = "clock_unknown";
    public const string AmbiguousRing = "ambiguous_ring";
}

public static class FindingCode
{
    public const string ClockRegression = "CLOCK_REGRESSION";
    public const string TrueTimeRegression = "TRUE_TIME_REGRESSION";
    public const string CheckMismatch = "CHECK_MISMATCH";
    public const string PreOutageDeviation = "PRE_OUTAGE_DEVIATION";
    public const string UncheckedSegment = "UNCHECKED_SEGMENT";
    public const string SeqGap = "SEQ_GAP";
    public const string ConflictingDuplicate = "CONFLICTING_DUPLICATE";
    public const string ImplausibleSpeed = "IMPLAUSIBLE_SPEED";
    public const string UnknownRingAtLoft = "UNKNOWN_RING_AT_LOFT";
    public const string ValueOutOfRange = "VALUE_OUT_OF_RANGE";

    // Not listed in SPEC §5 but required by "ignored/omitted + audit finding" in SPEC §4.2 / §4.5.
    public const string AmbiguousRing = "AMBIGUOUS_RING";
    public const string MissingDistance = "MISSING_DISTANCE";
}

public static class Severity
{
    public const string Error = "error";
    public const string Warning = "warning";
    public const string Info = "info";
}

public sealed record RaceResult(string Ring, decimal SpeedMPerMin);

/// <summary>How one arrival event was interpreted (clock correction and, for a finish, the speed).</summary>
public sealed record ArrivalEvidence(
    string TimerId,
    long Seq,
    string ArrivalRing,
    DateTimeOffset Clock,
    int Segment,
    decimal? OffsetSeconds,
    long? ClockCheckSeq,
    DateTimeOffset? TrueTime,
    decimal? FlightSeconds,
    decimal? SpeedMPerMin,
    string? MatchedRing);

/// <summary>
/// <see cref="HomeTimerKnown"/>: a timer named like the entry's loft exists, so only its arrivals count (SPEC §4.3).
/// For <see cref="EntryStatus.PendingClock"/>, <see cref="Finish"/> is the provisional candidate that an earlier
/// arrival with unknown time may still displace (SPEC §4.4 pending guard).
/// </summary>
public sealed record EntryReport(
    string Ring,
    string LoftId,
    bool HomeTimerKnown,
    EntryStatus Status,
    decimal? DistanceM,
    ArrivalEvidence? Finish,
    IReadOnlyList<ArrivalEvidence> Pending);

public sealed record IgnoredArrival(
    string Reason,
    string? AttributedTo,
    ArrivalEvidence Arrival);

public sealed record Finding(
    string Code,
    string Severity,
    string? TimerId,
    IReadOnlyList<long> Seqs,
    string Message);

public sealed record RaceReport(
    string RaceId,
    DateTimeOffset ReleaseAt,
    IReadOnlyList<RaceResult> Results,
    IReadOnlyList<EntryReport> Entries,
    IReadOnlyList<IgnoredArrival> IgnoredArrivals,
    IReadOnlyList<Finding> Findings);
