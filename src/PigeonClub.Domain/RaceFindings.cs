namespace PigeonClub.Domain;

/// <summary>SPEC §4.2, §4.5, §5 findings about the race as a whole (not about one timer's integrity).</summary>
internal static class RaceFindings
{
    /// <summary>MISSING_DISTANCE: birds of these lofts cannot be ranked (§4.5).</summary>
    public static IEnumerable<Finding> MissingDistances(IEnumerable<string> lofts) =>
        lofts.Select(loft => new Finding(
            FindingCode.MissingDistance,
            Severity.Warning,
            null,
            [],
            $"Race has no positive distance for loft {loft}; its birds cannot be ranked."));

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
