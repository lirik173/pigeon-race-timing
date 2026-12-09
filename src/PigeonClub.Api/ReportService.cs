using PigeonClub.Domain;

namespace PigeonClub.Api;

/// <summary>Loads what one race needs from the store and runs the single pure computation.</summary>
public sealed class ReportService(IEventStore store)
{
    public async Task<RaceReport?> GetReportAsync(string raceId, CancellationToken ct)
    {
        var race = await store.GetRaceAsync(raceId, ct);
        return race is null ? null : await ComputeAsync(race, ct);
    }

    public async Task<RaceReport> ComputeAsync(Race race, CancellationToken ct)
    {
        var lofts = race.Entries.Select(e => e.LoftId).Distinct(StringComparer.Ordinal).ToList();
        var timerEvents = await store.GetTimerEventsForRaceAsync(race.RaceId, lofts, ct);
        var replacements = await store.GetRingReplacementsAsync(ct);
        var timers = timerEvents.Select(e => e.TimerId).Distinct(StringComparer.Ordinal).ToList();
        var conflicts = await store.GetConflictsAsync(race.RaceId, timers, ct);
        return RaceCalculator.Compute(race, timerEvents, replacements, conflicts);
    }
}
