using static System.FormattableString;

namespace PigeonClub.Domain;

/// <summary>SPEC §4.2, §4.5, §5 findings about the race as a whole (not about one timer's integrity).</summary>
internal static class RaceFindings
{
    public const decimal ImplausibleSpeedMPerMin = 2500m;

    /// <summary>MISSING_DISTANCE: birds of lofts without a positive distance cannot be ranked (§4.5).</summary>
    public static IEnumerable<Finding> MissingDistances(IEnumerable<EntryReport> entryReports) =>
        entryReports
            .Where(e => e.Status == EntryStatus.NoDistance && e.DistanceM is not > 0)
            .Select(e => e.LoftId)
            .Distinct(StringComparer.Ordinal)
            .Select(loft => new Finding(
            FindingCode.MissingDistance,
            Severity.Warning,
            null,
            [],
            $"Race has no positive distance for loft {loft}; its birds cannot be ranked."));

    /// <summary>
    /// VALUE_OUT_OF_RANGE (§4.0): a positive distance whose speed leaves the decimal range; the loft is treated as
    /// having no distance.
    /// </summary>
    public static IEnumerable<Finding> SpeedsOutOfRange(IEnumerable<EntryReport> entryReports) =>
        entryReports
            .Where(e => e.Status == EntryStatus.NoDistance && e.DistanceM > 0 && e.Finish is not null)
            .Select(e => new Finding(
                FindingCode.ValueOutOfRange,
                Severity.Warning,
                e.Finish!.TimerId,
                [e.Finish.Seq],
                Invariant($"Speed of bird {e.Ring} over {e.DistanceM} m in {e.Finish.FlightSeconds} s exceeds the decimal range; ")
                + $"loft {e.LoftId} is treated as having no distance."));

    /// <summary>IMPLAUSIBLE_SPEED (§5): a ranked bird faster than the plausible maximum (compared unrounded).</summary>
    public static IEnumerable<Finding> ImplausibleSpeeds(IEnumerable<(EntryReport Report, decimal Speed)> ranked) =>
        ranked
            .Where(r => r.Speed > ImplausibleSpeedMPerMin)
            .Select(r => new Finding(
                FindingCode.ImplausibleSpeed,
                Severity.Warning,
                r.Report.Finish!.TimerId,
                [r.Report.Finish.Seq],
                Invariant($"Bird {r.Report.Ring} flew {r.Report.Finish.SpeedMPerMin} m/min, above the plausible maximum of {ImplausibleSpeedMPerMin} m/min.")));

    /// <summary>AMBIGUOUS_RING: a ring links to several entries, so the arrival is ignored (§4.2).</summary>
    public static IEnumerable<Finding> AmbiguousRings(IEnumerable<(CorrectedEvent Arrival, IReadOnlyList<Entry> Entries)> ambiguous) =>
        ambiguous.Select(a => new Finding(
            FindingCode.AmbiguousRing,
            Severity.Warning,
            a.Arrival.Event.TimerId,
            [a.Arrival.Event.Seq],
            $"Ring {a.Arrival.Event.Ring} is linked by ring replacements to several entries "
            + $"({string.Join(", ", a.Entries.Select(e => e.Ring).OrderBy(r => r, StringComparer.Ordinal))}); arrival ignored."));

    /// <summary>
    /// UNKNOWN_RING_AT_LOFT (hint only): an un-entered ring arrived after release at a loft whose entered bird never
    /// arrived — possibly an unreported ring replacement.
    /// </summary>
    public static IEnumerable<Finding> UnknownRingsAtLoft(IEnumerable<CorrectedEvent> notEnteredAfterRelease, IEnumerable<EntryReport> entryReports)
    {
        var notArrivedByLoft = entryReports
            .Where(e => e.Status == EntryStatus.NotArrived)
            .ToLookup(e => e.LoftId, e => e.Ring, StringComparer.Ordinal);

        return notEnteredAfterRelease
            .Where(a => notArrivedByLoft.Contains(a.Event.TimerId))
            .GroupBy(a => (a.Event.TimerId, Ring: a.Event.Ring ?? string.Empty))
            .Select(group => new Finding(
                FindingCode.UnknownRingAtLoft,
                Severity.Info,
                group.Key.TimerId,
                group.Select(a => a.Event.Seq).OrderBy(s => s).ToList(),
                $"Un-entered ring {group.Key.Ring} arrived after release at loft {group.Key.TimerId}, whose entered bird(s) "
                + $"{string.Join(", ", notArrivedByLoft[group.Key.TimerId].OrderBy(r => r, StringComparer.Ordinal))} never arrived. Possible unreported ring replacement."));
    }

    /// <summary>CONFLICTING_DUPLICATE: a re-send of this race or of one of its timers' events carried another payload.</summary>
    public static IEnumerable<Finding> ConflictingDuplicates(string raceId, IEnumerable<Conflict> conflicts, IReadOnlySet<string> relevantTimers) =>
        conflicts
            .Where(c => c.Concerns(raceId, relevantTimers))
            .GroupBy(c => (c.Kind, c.Key, c.TimerId, c.Seq))
            .Select(group =>
            {
                var (kind, _, timerId, seq) = group.Key;
                return new Finding(
                    FindingCode.ConflictingDuplicate,
                    Severity.Warning,
                    timerId,
                    seq is { } s ? [s] : [],
                    kind == ConflictKind.Race
                        ? $"Race {raceId} was re-sent with a different payload; the first version is used."
                        : $"Timer {timerId} re-sent seq {seq} with a different payload; the first version is used.");
            });
}
