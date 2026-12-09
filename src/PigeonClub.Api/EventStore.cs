using PigeonClub.Domain;

namespace PigeonClub.Api;

public enum AppendOutcome
{
    /// <summary>First time this dedupe key was seen; stored.</summary>
    Accepted,

    /// <summary>Same key, same canonical payload: a retry. Nothing changes.</summary>
    Duplicate,

    /// <summary>Same key, different payload: first write wins, the re-send is recorded in event_conflicts.</summary>
    Conflict,
}

/// <summary>
/// Append-only, idempotent event log (SPEC §3). Dedupe keys: timer events → (timer_id, seq),
/// race → race_id, ring_replaced → (old_ring, new_ring). First write wins.
/// </summary>
public interface IEventStore
{
    Task InitializeAsync(CancellationToken ct);

    Task<bool> PingAsync(CancellationToken ct);

    Task<AppendOutcome> AppendAsync(IncomingEvent incoming, CancellationToken ct);

    Task<Race?> GetRaceAsync(string raceId, CancellationToken ct);

    /// <summary>Most recent races first (by release_at), at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<Race>> ListRacesAsync(int limit, CancellationToken ct);

    /// <summary>
    /// Full history of every timer that sent an arrival for <paramref name="raceId"/>, plus of the timers in
    /// <paramref name="extraTimerIds"/> (the race's loft ids). Full history is needed because power_on and
    /// clock_check carry no race id; the loft-named timers are needed even without arrivals for this race, because
    /// their existence decides each entry's home timer (SPEC §4.3).
    /// </summary>
    Task<IReadOnlyList<TimerEvent>> GetTimerEventsForRaceAsync(string raceId, IReadOnlyCollection<string> extraTimerIds, CancellationToken ct);

    Task<IReadOnlyList<RingReplacement>> GetRingReplacementsAsync(CancellationToken ct);

    Task<IReadOnlyList<Conflict>> GetConflictsAsync(string raceId, IReadOnlyCollection<string> timerIds, CancellationToken ct);
}

/// <summary>Dedupe key and conflict descriptor shared by both store implementations.</summary>
internal static class EventKeys
{
    public static Conflict ConflictFor(IncomingEvent incoming) => incoming switch
    {
        IncomingTimerEvent t => new Conflict(ConflictKind.Timer, $"{t.Event.TimerId}#{t.Event.Seq}", t.Event.TimerId, t.Event.Seq),
        IncomingRace r => new Conflict(ConflictKind.Race, r.Race.RaceId, RaceId: r.Race.RaceId),
        IncomingRingReplacement x => new Conflict(ConflictKind.RingReplaced, $"{x.Replacement.OldRing}->{x.Replacement.NewRing}"),
        _ => throw new ArgumentOutOfRangeException(nameof(incoming)),
    };
}

/// <summary>In-process store for tests (and for running without a database).</summary>
public sealed class InMemoryEventStore : IEventStore
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, IncomingRace> _races = new(StringComparer.Ordinal);
    private readonly Dictionary<(string TimerId, long Seq), IncomingTimerEvent> _timerEvents = new();
    private readonly Dictionary<(string Old, string New), IncomingRingReplacement> _rings = new();
    private readonly HashSet<(Conflict Conflict, string Incoming)> _conflicts = [];

    public Task InitializeAsync(CancellationToken ct) => Task.CompletedTask;

    public Task<bool> PingAsync(CancellationToken ct) => Task.FromResult(true);

    public Task<AppendOutcome> AppendAsync(IncomingEvent incoming, CancellationToken ct)
    {
        lock (_lock)
        {
            string? existing = incoming switch
            {
                IncomingRace r => TryAdd(_races, r.Race.RaceId, r),
                IncomingTimerEvent t => TryAdd(_timerEvents, (t.Event.TimerId, t.Event.Seq), t),
                IncomingRingReplacement x => TryAdd(_rings, (x.Replacement.OldRing, x.Replacement.NewRing), x),
                _ => throw new ArgumentOutOfRangeException(nameof(incoming)),
            };

            if (existing is null)
            {
                return Task.FromResult(AppendOutcome.Accepted);
            }

            if (existing == incoming.CanonicalJson)
            {
                return Task.FromResult(AppendOutcome.Duplicate);
            }

            _conflicts.Add((EventKeys.ConflictFor(incoming), incoming.CanonicalJson));
            return Task.FromResult(AppendOutcome.Conflict);
        }
    }

    private static string? TryAdd<TKey, TValue>(Dictionary<TKey, TValue> map, TKey key, TValue value)
        where TKey : notnull
        where TValue : IncomingEvent
    {
        if (map.TryGetValue(key, out var existing))
        {
            return existing.CanonicalJson;
        }

        map[key] = value;
        return null;
    }

    public Task<Race?> GetRaceAsync(string raceId, CancellationToken ct)
    {
        lock (_lock)
        {
            return Task.FromResult(_races.TryGetValue(raceId, out var r) ? r.Race : null);
        }
    }

    public Task<IReadOnlyList<Race>> ListRacesAsync(int limit, CancellationToken ct)
    {
        lock (_lock)
        {
            IReadOnlyList<Race> list = _races.Values
                .Select(r => r.Race)
                .OrderByDescending(r => r.ReleaseAt)
                .ThenBy(r => r.RaceId, StringComparer.Ordinal)
                .Take(limit)
                .ToList();
            return Task.FromResult(list);
        }
    }

    public Task<IReadOnlyList<TimerEvent>> GetTimerEventsForRaceAsync(string raceId, IReadOnlyCollection<string> extraTimerIds, CancellationToken ct)
    {
        lock (_lock)
        {
            var timers = new HashSet<string>(extraTimerIds, StringComparer.Ordinal);
            foreach (var t in _timerEvents.Values)
            {
                if (t.Event.RaceId == raceId)
                {
                    timers.Add(t.Event.TimerId);
                }
            }

            IReadOnlyList<TimerEvent> list = _timerEvents.Values
                .Where(t => timers.Contains(t.Event.TimerId))
                .Select(t => t.Event)
                .ToList();
            return Task.FromResult(list);
        }
    }

    public Task<IReadOnlyList<RingReplacement>> GetRingReplacementsAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            IReadOnlyList<RingReplacement> list = _rings.Values.Select(r => r.Replacement).ToList();
            return Task.FromResult(list);
        }
    }

    public Task<IReadOnlyList<Conflict>> GetConflictsAsync(string raceId, IReadOnlyCollection<string> timerIds, CancellationToken ct)
    {
        var timers = new HashSet<string>(timerIds, StringComparer.Ordinal);
        lock (_lock)
        {
            IReadOnlyList<Conflict> list = _conflicts
                .Select(c => c.Conflict)
                .Where(c => c.Concerns(raceId, timers))
                .ToList();
            return Task.FromResult(list);
        }
    }
}
