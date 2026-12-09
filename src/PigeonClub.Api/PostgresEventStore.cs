using Npgsql;
using NpgsqlTypes;
using PigeonClub.Domain;

namespace PigeonClub.Api;

/// <summary>
/// Postgres event log. Plain SQL, schema created idempotently at startup. Every row keeps the canonical
/// event JSON (<c>body</c>); domain objects are decoded from it with <see cref="EventParser.DecodeStored"/>, which
/// skips ingestion-only limits so that a stored event stays readable when those limits tighten (SPEC §4.0).
/// Idempotency relies on primary keys + <c>ON CONFLICT DO NOTHING</c>, never on check-then-insert.
/// </summary>
public sealed class PostgresEventStore(NpgsqlDataSource dataSource, ILogger<PostgresEventStore> logger) : IEventStore
{
    // Compose starts the app next to a database that may take a while to accept connections.
    private const int MaxConnectAttempts = 60;
    private static readonly TimeSpan ConnectRetryDelay = TimeSpan.FromSeconds(2);

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS race_events (
            race_id     text        PRIMARY KEY,
            release_at  timestamptz NOT NULL,
            body        jsonb       NOT NULL,
            received_at timestamptz NOT NULL DEFAULT now()
        );
        CREATE TABLE IF NOT EXISTS timer_events (
            timer_id    text        NOT NULL,
            seq         bigint      NOT NULL,
            type        text        NOT NULL,
            race_id     text        NULL,
            body        jsonb       NOT NULL,
            received_at timestamptz NOT NULL DEFAULT now(),
            PRIMARY KEY (timer_id, seq)
        );
        CREATE INDEX IF NOT EXISTS timer_events_race_id ON timer_events (race_id) WHERE race_id IS NOT NULL;
        CREATE TABLE IF NOT EXISTS ring_replacements (
            old_ring    text        NOT NULL,
            new_ring    text        NOT NULL,
            body        jsonb       NOT NULL,
            received_at timestamptz NOT NULL DEFAULT now(),
            PRIMARY KEY (old_ring, new_ring)
        );
        CREATE TABLE IF NOT EXISTS event_conflicts (
            id          bigserial   PRIMARY KEY,
            kind        text        NOT NULL,
            key         text        NOT NULL,
            timer_id    text        NULL,
            seq         bigint      NULL,
            race_id     text        NULL,
            existing    jsonb       NOT NULL,
            incoming    jsonb       NOT NULL,
            received_at timestamptz NOT NULL DEFAULT now()
        );
        CREATE UNIQUE INDEX IF NOT EXISTS event_conflicts_once ON event_conflicts (kind, key, md5(incoming::text));
        """;

    public async Task InitializeAsync(CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var cmd = dataSource.CreateCommand(Schema);
                await cmd.ExecuteNonQueryAsync(ct);
                logger.LogInformation("Database schema ready");
                return;
            }
            catch (Exception ex) when (ex is NpgsqlException or System.Net.Sockets.SocketException && attempt < MaxConnectAttempts)
            {
                logger.LogWarning("Database not reachable yet (attempt {Attempt}): {Message}", attempt, ex.Message);
                await Task.Delay(ConnectRetryDelay, ct);
            }
        }
    }

    public async Task<bool> PingAsync(CancellationToken ct)
    {
        try
        {
            await using var cmd = dataSource.CreateCommand("SELECT 1");
            await cmd.ExecuteScalarAsync(ct);
            return true;
        }
        catch (NpgsqlException)
        {
            return false;
        }
    }

    public async Task<AppendOutcome> AppendAsync(IncomingEvent incoming, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);

        var (insertSql, selectSql, bind) = incoming switch
        {
            IncomingRace r => (
                "INSERT INTO race_events (race_id, release_at, body) VALUES (@k1, @release_at, @body) ON CONFLICT DO NOTHING",
                "SELECT body = @body, body::text FROM race_events WHERE race_id = @k1",
                (Action<NpgsqlParameterCollection>)(p =>
                {
                    p.AddWithValue("k1", r.Race.RaceId);
                    p.AddWithValue("release_at", r.Race.ReleaseAt.UtcDateTime);
                })),
            IncomingTimerEvent t => (
                "INSERT INTO timer_events (timer_id, seq, type, race_id, body) VALUES (@k1, @k2, @type, @race_id, @body) ON CONFLICT DO NOTHING",
                "SELECT body = @body, body::text FROM timer_events WHERE timer_id = @k1 AND seq = @k2",
                p =>
                {
                    p.AddWithValue("k1", t.Event.TimerId);
                    p.AddWithValue("k2", t.Event.Seq);
                    p.AddWithValue("type", t.Event.Type.ToString());
                    p.AddWithValue("race_id", (object?)t.Event.RaceId ?? DBNull.Value);
                }
            ),
            IncomingRingReplacement x => (
                "INSERT INTO ring_replacements (old_ring, new_ring, body) VALUES (@k1, @k2, @body) ON CONFLICT DO NOTHING",
                "SELECT body = @body, body::text FROM ring_replacements WHERE old_ring = @k1 AND new_ring = @k2",
                p =>
                {
                    p.AddWithValue("k1", x.Replacement.OldRing);
                    p.AddWithValue("k2", x.Replacement.NewRing);
                }
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(incoming)),
        };

        await using (var insert = new NpgsqlCommand(insertSql, conn))
        {
            bind(insert.Parameters);
            insert.Parameters.Add(new NpgsqlParameter("body", NpgsqlDbType.Jsonb) { Value = incoming.CanonicalJson });
            if (await insert.ExecuteNonQueryAsync(ct) == 1)
            {
                return AppendOutcome.Accepted;
            }
        }

        bool same;
        string existing;
        await using (var select = new NpgsqlCommand(selectSql, conn))
        {
            bind(select.Parameters);
            select.Parameters.Add(new NpgsqlParameter("body", NpgsqlDbType.Jsonb) { Value = incoming.CanonicalJson });
            await using var reader = await select.ExecuteReaderAsync(ct);
            // The insert hit an existing key and rows are never deleted, so the row is there.
            await reader.ReadAsync(ct);
            same = reader.GetBoolean(0);
            existing = reader.GetString(1);
        }

        if (same)
        {
            return AppendOutcome.Duplicate;
        }

        var c = EventKeys.ConflictFor(incoming);
        await using (var conflict = new NpgsqlCommand(
                         """
                         INSERT INTO event_conflicts (kind, key, timer_id, seq, race_id, existing, incoming)
                         VALUES (@kind, @key, @timer_id, @seq, @race_id, @existing, @incoming)
                         ON CONFLICT DO NOTHING
                         """,
                         conn))
        {
            conflict.Parameters.AddWithValue("kind", c.Kind);
            conflict.Parameters.AddWithValue("key", c.Key);
            conflict.Parameters.AddWithValue("timer_id", (object?)c.TimerId ?? DBNull.Value);
            conflict.Parameters.AddWithValue("seq", (object?)c.Seq ?? DBNull.Value);
            conflict.Parameters.AddWithValue("race_id", (object?)c.RaceId ?? DBNull.Value);
            conflict.Parameters.Add(new NpgsqlParameter("existing", NpgsqlDbType.Jsonb) { Value = existing });
            conflict.Parameters.Add(new NpgsqlParameter("incoming", NpgsqlDbType.Jsonb) { Value = incoming.CanonicalJson });
            await conflict.ExecuteNonQueryAsync(ct);
        }

        return AppendOutcome.Conflict;
    }

    public async Task<Race?> GetRaceAsync(string raceId, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand("SELECT body::text FROM race_events WHERE race_id = @id");
        cmd.Parameters.AddWithValue("id", raceId);
        var body = await cmd.ExecuteScalarAsync(ct) as string;
        return body is null ? null : ((IncomingRace)EventParser.DecodeStored(body)).Race;
    }

    public async Task<IReadOnlyList<Race>> ListRacesAsync(int limit, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            "SELECT body::text FROM race_events ORDER BY release_at DESC, race_id LIMIT @limit");
        cmd.Parameters.AddWithValue("limit", limit);
        var list = new List<Race>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(((IncomingRace)EventParser.DecodeStored(reader.GetString(0))).Race);
        }

        return list;
    }

    public async Task<IReadOnlyList<TimerEvent>> GetTimerEventsForRaceAsync(string raceId, IReadOnlyCollection<string> extraTimerIds, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            """
            SELECT body::text FROM timer_events
            WHERE timer_id IN (SELECT timer_id FROM timer_events WHERE race_id = @race_id
                               UNION SELECT unnest(@extra))
            """);
        cmd.Parameters.AddWithValue("race_id", raceId);
        cmd.Parameters.AddWithValue("extra", extraTimerIds.ToArray());
        var list = new List<TimerEvent>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(((IncomingTimerEvent)EventParser.DecodeStored(reader.GetString(0))).Event);
        }

        return list;
    }

    public async Task<IReadOnlyList<RingReplacement>> GetRingReplacementsAsync(CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand("SELECT old_ring, new_ring FROM ring_replacements");
        var list = new List<RingReplacement>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new RingReplacement(reader.GetString(0), reader.GetString(1)));
        }

        return list;
    }

    public async Task<IReadOnlyList<Conflict>> GetConflictsAsync(string raceId, IReadOnlyCollection<string> timerIds, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            """
            SELECT kind, key, timer_id, seq, race_id FROM event_conflicts
            WHERE (kind = @race_kind AND race_id = @race_id) OR (kind = @timer_kind AND timer_id = ANY(@timers))
            """);
        cmd.Parameters.AddWithValue("race_kind", ConflictKind.Race);
        cmd.Parameters.AddWithValue("timer_kind", ConflictKind.Timer);
        cmd.Parameters.AddWithValue("race_id", raceId);
        cmd.Parameters.AddWithValue("timers", timerIds.ToArray());
        var list = new List<Conflict>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new Conflict(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        }

        return list;
    }
}
