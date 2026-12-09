using System.Globalization;

namespace PigeonClub.Simulator;

/// <summary>Instants are whole UTC seconds since the Unix epoch.</summary>
public static class Iso
{
    public static string Format(long unixSeconds) =>
        DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime
            .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static long Parse(string iso) =>
        DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUnixTimeSeconds();
}

public enum TimerEventKind { Arrival, PowerOn, ClockCheck }

/// <summary>Why a timer event physically happened (ground truth, never sent to the app).</summary>
public enum Cause
{
    FirstArrival,   // entered bird, first entry into its home loft after release = the finish
    PreRelease,     // entered bird walked into its loft before release (before basketing)
    ReEntry,        // entered bird went out and came back after its finish
    NotEntered,     // bird of the club that is not in this race
    ForeignVisit,   // entered bird walked into another loft before reaching home: not a finish (SPEC §4.3)
    Outage,         // power came back after an outage: clock reset, power_on sent
    JudgeCheck,     // judge read the clock (does not set it)
}

public enum ReportPolicy { InTime, Late, Never }

/// <summary>One thing a timer recorded, with both what it physically was and what it emitted.</summary>
public sealed record TimerRecord(
    string TimerId,
    long Seq,
    TimerEventKind Kind,
    Cause Cause,
    long TrueTime,
    long Clock,
    int Segment,
    string? Ring,
    string? RaceId,
    bool Cheated);

public sealed record RingReplacementTruth(string OldRing, string NewRing, ReportPolicy Policy, string BirdKey);

public sealed record EntryTruth(
    string EntryRing,
    string WornRing,
    string LoftId,
    string BirdKey,
    bool Lost,
    long? FirstArrivalTrueTime,
    int? FirstArrivalSegment,
    bool RingLinkReported,
    bool ClockRecoverable);

public sealed class FaultLog
{
    public int Duplicates;
    public bool Shuffled;
    public string? SilentTimer;
    public int Outages;
    public int DoubleOutageTimers;
    public int FactoryResets;
    public int ChecksBeforeArrival;
    public int IdleChecks;
    public int PreReleaseEntries;
    public int ReEntries;
    public int NotEnteredArrivals;
    public int ForeignLoftVisits;
    public int LostBirds;
    public int ReplacementsInTime;
    public int ReplacementsLate;
    public int ReplacementsNever;
    public int ReplacementChains;
    public int RoundingTraps;
    public int DecimalTraps;
    public int CheatedArrivals;
    /// <summary>Live mode: how the cheating loft falsified its clock this day ("set-back-7min", "rewound-2"), or null.</summary>
    public string? CheatVariant;

    public override string ToString() =>
        $"dup={Duplicates} shuffled={Shuffled} silent={SilentTimer ?? "-"} outages={Outages} doubleOutage={DoubleOutageTimers} " +
        $"factoryReset={FactoryResets} preRelease={PreReleaseEntries} reEntry={ReEntries} notEntered={NotEnteredArrivals} foreignVisit={ForeignLoftVisits} " +
        $"lost={LostBirds} ringInTime={ReplacementsInTime} ringLate={ReplacementsLate} ringNever={ReplacementsNever} " +
        $"chains={ReplacementChains} roundingTrap={RoundingTraps} decimalTrap={DecimalTraps} cheated={CheatedArrivals}" +
        // appended only when present, so honest (verify) scenario descriptions stay byte-identical
        (CheatVariant is null ? "" : $" cheat={CheatVariant}");
}

public sealed record RaceTruth(
    int Index,
    string RaceId,
    long ReleaseAt,
    IReadOnlyList<KeyValuePair<string, long>> DistancesM,
    IReadOnlyList<EntryTruth> Entries,
    IReadOnlyList<TimerRecord> TimerRecords,
    IReadOnlyList<RingReplacementTruth> Replacements,
    FaultLog Faults);

public sealed record ExpectedResult(string Ring, decimal SpeedMPerMin);

/// <summary>
/// Expected results straight from the ground truth. Deliberately does not look at clocks, seqs or the event stream:
/// it reads the true finish instant the world model decided, and only asks whether the app can possibly know it.
/// </summary>
public static class Oracle
{
    public static IReadOnlyList<ExpectedResult> Expected(RaceTruth race)
    {
        var finished = new List<(string Ring, long D, long S)>();
        foreach (var e in race.Entries)
        {
            if (e.Lost || e.FirstArrivalTrueTime is null) continue;      // never came home
            if (!e.RingLinkReported) continue;                           // app cannot tie worn ring to entry ring
            if (!e.ClockRecoverable) continue;                           // outage segment never checked
            long d = race.DistancesM.First(kv => kv.Key == e.LoftId).Value;
            if (d <= 0) continue;
            long s = e.FirstArrivalTrueTime.Value - race.ReleaseAt;
            if (s <= 0) throw new InvalidOperationException("generator bug: finish not after release");
            finished.Add((e.EntryRing, d, s));
        }

        finished.Sort((a, b) =>
        {
            // exact comparison of d/s (speed ∝ d/s): d_a*s_b vs d_b*s_a, descending
            int c = (b.D * a.S).CompareTo(a.D * b.S);
            return c != 0 ? c : string.CompareOrdinal(a.Ring, b.Ring);
        });
        return finished.Select(f => new ExpectedResult(f.Ring, Speed.MetresPerMinute(f.D, f.S))).ToList();
    }
}

public static class Speed
{
    /// <summary>
    /// 60·d/s rounded to 2 decimals, midpoint away from zero, computed exactly in integers
    /// (no intermediate division, so no representation error can move a value across a midpoint).
    /// </summary>
    public static decimal MetresPerMinute(long distanceM, long flightSeconds)
    {
        if (distanceM <= 0 || flightSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(flightSeconds));
        long num = checked(6000L * distanceM);   // speed·100 = 6000·d/s
        long q = num / flightSeconds;
        long r = num % flightSeconds;
        if (2 * r >= flightSeconds) q++;         // half or more → away from zero (all values positive)
        return q / 100m;
    }
}
