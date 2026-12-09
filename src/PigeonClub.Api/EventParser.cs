using System.Globalization;
using System.Text;
using System.Text.Json;
using PigeonClub.Domain;

namespace PigeonClub.Api;

/// <summary>A validated incoming event plus its canonical JSON (used for storage and conflict detection).</summary>
public abstract record IncomingEvent(string CanonicalJson);

public sealed record IncomingRace(Race Race, string CanonicalJson) : IncomingEvent(CanonicalJson);

public sealed record IncomingTimerEvent(TimerEvent Event, string CanonicalJson) : IncomingEvent(CanonicalJson);

public sealed record IncomingRingReplacement(RingReplacement Replacement, string CanonicalJson) : IncomingEvent(CanonicalJson);

public sealed class EventFormatException(string message) : Exception(message);

/// <summary>
/// Reads protocol events (SPEC §3 "Ingestion rules"). Liberal in what it accepts:
/// ids may be strings or numbers, <c>seq</c> may be a numeric string, distances int/float/numeric string,
/// timestamps any ISO 8601 with Z or an offset (no offset → UTC), fractional seconds allowed.
/// Unknown extra fields are ignored (and are not part of the canonical form, so they never cause a conflict).
/// An arrival may lack a race id (the timer records every entry; decision in docs/ASSUMPTIONS.md), and a distance that is null or not a
/// number only leaves that loft without a distance (SPEC §4.5) instead of losing the whole race.
/// Text that cannot be stored (NUL, lone UTF-16 surrogates, ids over <see cref="MaxIdBytes"/>) is a 400, never a 5xx
/// from the database.
/// </summary>
public static class EventParser
{
    /// <summary>
    /// SPEC §4.0: ids are primary-key columns in Postgres, whose B-tree rows are limited to 2704 bytes; a longer id is a
    /// 400 with a reason instead of a 500 from the database. Counted in UTF-8 bytes, because that is what the index
    /// stores: the widest key (two rings plus a separator) then stays far below the limit.
    /// </summary>
    public const int MaxIdBytes = 512;

    // SPEC §4.0: a stored event is always readable. Ingestion-only limits are checked when an event arrives and never
    // again when its stored body is read back, so tightening one cannot break rows written by an earlier version.
    private static readonly EventDecoder Ingestion = new(WithinMaxIdBytes);
    private static readonly EventDecoder Storage = new(static (id, _) => id);

    /// <summary>Validates an event received over HTTP against every ingestion rule.</summary>
    public static IncomingEvent ParseIncoming(JsonElement root) => Ingestion.Event(root);

    /// <summary>Decodes a canonical body read back from the store, without ingestion-only limits.</summary>
    public static IncomingEvent DecodeStored(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return Storage.Event(doc.RootElement);
    }

    private static string WithinMaxIdBytes(string id, string what) =>
        Encoding.UTF8.GetByteCount(id) > MaxIdBytes
            ? throw new EventFormatException($"{what} is longer than {MaxIdBytes} bytes of UTF-8")
            : id;

    /// <summary>Field decoding shared by both entry points; <paramref name="checkId"/> is the only rule that differs.</summary>
    private sealed class EventDecoder(Func<string, string, string> checkId)
    {
        public IncomingEvent Event(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new EventFormatException("event must be a JSON object");
            }

            var type = RequiredString(root, "type").Trim().ToLowerInvariant();
            return type switch
            {
                WireType.Race => ParseRace(root),
                WireType.Arrival => Timer(TimerEvent.Arrival(
                    RequiredId(root, "timer_id"),
                    RequiredSeq(root),
                    RequiredTime(root, "clock"),
                    OptionalId(root, "race_id"),
                    RequiredId(root, "ring"))),
                WireType.PowerOn => Timer(TimerEvent.PowerOn(
                    RequiredId(root, "timer_id"),
                    RequiredSeq(root),
                    RequiredTime(root, "clock"))),
                WireType.ClockCheck => Timer(TimerEvent.ClockCheck(
                    RequiredId(root, "timer_id"),
                    RequiredSeq(root),
                    RequiredTime(root, "clock"),
                    RequiredTime(root, "true_time"))),
                WireType.RingReplaced => Ring(new RingReplacement(RequiredId(root, "old_ring"), RequiredId(root, "new_ring"))),
                _ => throw new EventFormatException($"unknown event type '{type}'"),
            };
        }

        private IncomingRace ParseRace(JsonElement root)
        {
            var raceId = RequiredId(root, "race_id");
            var releaseAt = RequiredTime(root, "release_at");

            if (!root.TryGetProperty("entries", out var entriesEl) || entriesEl.ValueKind != JsonValueKind.Array)
            {
                throw new EventFormatException("'entries' must be an array");
            }

            var entries = new List<Entry>();
            foreach (var item in entriesEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new EventFormatException("each entry must be an object {ring, loft_id}");
                }

                entries.Add(new Entry(RequiredId(item, "ring"), RequiredId(item, "loft_id")));
            }

            if (!root.TryGetProperty("distances_m", out var distEl) || distEl.ValueKind != JsonValueKind.Object)
            {
                throw new EventFormatException("'distances_m' must be an object loft_id -> metres");
            }

            var distances = new Dictionary<string, decimal>(StringComparer.Ordinal);
            foreach (var prop in distEl.EnumerateObject())
            {
                var loftId = PropertyName(prop, "distances_m");
                if (Distance(prop.Value, $"distances_m.{loftId}") is { } metres)
                {
                    distances[loftId] = metres;
                }
            }

            var race = new Race(raceId, releaseAt, entries, distances);
            return new IncomingRace(race, Canonical(race));
        }

        private static IncomingTimerEvent Timer(TimerEvent e) => new(e, Canonical(e));

        private static IncomingRingReplacement Ring(RingReplacement r) => new(r, Canonical(r));

        // ---------- field readers ----------

        private static string RequiredString(JsonElement obj, string name)
        {
            if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String)
            {
                throw new EventFormatException($"missing or non-string field '{name}'");
            }

            return Text(el, name);
        }

        /// <summary>A JSON string that Postgres can store: valid UTF-16 (no lone surrogate) and no NUL character.</summary>
        private static string Text(JsonElement el, string name)
        {
            string text;
            try
            {
                text = el.GetString()!;
            }
            catch (InvalidOperationException)
            {
                throw new EventFormatException($"field '{name}' is not valid Unicode text");
            }

            return RejectNul(text, name);
        }

        private string PropertyName(JsonProperty prop, string objectName)
        {
            string text;
            try
            {
                text = prop.Name;
            }
            catch (InvalidOperationException)
            {
                throw new EventFormatException($"a key of '{objectName}' is not valid Unicode text");
            }

            return checkId(RejectNul(text, objectName), $"a key of '{objectName}'");
        }

        private static string RejectNul(string text, string name) =>
            text.Contains('\0', StringComparison.Ordinal)
                ? throw new EventFormatException($"field '{name}' contains a NUL character")
                : text;

        /// <summary>An identifier that may be absent: null, missing, empty or blank all mean "none".</summary>
        private string? OptionalId(JsonElement obj, string name) =>
            !obj.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null
            || (el.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(Text(el, name)))
                ? null
                : RequiredId(obj, name);

        /// <summary>An identifier: a non-empty string, or a number taken by its literal text.</summary>
        private string RequiredId(JsonElement obj, string name)
        {
            if (!obj.TryGetProperty(name, out var el))
            {
                throw new EventFormatException($"missing field '{name}'");
            }

            var value = el.ValueKind switch
            {
                JsonValueKind.String => Text(el, name),
                JsonValueKind.Number => el.GetRawText(),
                _ => null,
            };

            if (string.IsNullOrWhiteSpace(value))
            {
                throw new EventFormatException($"field '{name}' must be a non-empty string");
            }

            return checkId(value, $"field '{name}'");
        }

        private static long RequiredSeq(JsonElement obj)
        {
            if (!obj.TryGetProperty("seq", out var el))
            {
                throw new EventFormatException("missing field 'seq'");
            }

            if (el.ValueKind == JsonValueKind.Number)
            {
                if (el.TryGetInt64(out var n))
                {
                    return n;
                }

                if (el.TryGetDecimal(out var d) && d == decimal.Truncate(d) && d is >= long.MinValue and <= long.MaxValue)
                {
                    return (long)d;
                }
            }
            else if (el.ValueKind == JsonValueKind.String
                     && long.TryParse(Text(el, "seq").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s))
            {
                return s;
            }

            throw new EventFormatException("field 'seq' must be an integer");
        }

        private static DateTimeOffset RequiredTime(JsonElement obj, string name)
        {
            var text = RequiredString(obj, name).Trim();
            if (DateTimeOffset.TryParse(
                    text,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces,
                    out var value))
            {
                return value.ToUniversalTime();
            }

            throw new EventFormatException($"field '{name}' is not an ISO 8601 timestamp: '{text}'");
        }

        /// <summary>
        /// A loft distance, or null when the value is not a number (null, text, bool…): that loft then has no distance.
        /// A JSON number too large for <see cref="decimal"/> stays a 400 (SPEC §3).
        /// </summary>
        private static decimal? Distance(JsonElement el, string name)
        {
            if (el.ValueKind == JsonValueKind.Number)
            {
                return el.TryGetDecimal(out var d)
                    ? DecimalText.TrimTrailingZeros(d)
                    : throw new EventFormatException($"field '{name}' is too large");
            }

            if (el.ValueKind == JsonValueKind.String
                && decimal.TryParse(Text(el, name).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
            {
                return DecimalText.TrimTrailingZeros(s);
            }

            return null;
        }
    }

    // ---------- canonical form ----------

    public static string FormatTime(DateTimeOffset t) =>
        t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private static string Write(Action<Utf8JsonWriter> body)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            body(w);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string Canonical(Race race) => Write(w =>
    {
        w.WriteString("type", WireType.Race);
        w.WriteString("race_id", race.RaceId);
        w.WriteString("release_at", FormatTime(race.ReleaseAt));
        w.WriteStartArray("entries");
        foreach (var e in race.Entries)
        {
            w.WriteStartObject();
            w.WriteString("ring", e.Ring);
            w.WriteString("loft_id", e.LoftId);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteStartObject("distances_m");
        foreach (var (loft, metres) in race.DistancesM.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            w.WriteNumber(loft, metres);
        }

        w.WriteEndObject();
    });

    private static string Canonical(TimerEvent e) => Write(w =>
    {
        w.WriteString("type", WireType.Of(e.Type));
        w.WriteString("timer_id", e.TimerId);
        w.WriteNumber("seq", e.Seq);
        w.WriteString("clock", FormatTime(e.Clock));
        if (e.RaceId is not null)
        {
            w.WriteString("race_id", e.RaceId);
        }

        if (e.Ring is not null)
        {
            w.WriteString("ring", e.Ring);
        }

        if (e.TrueTime is { } t)
        {
            w.WriteString("true_time", FormatTime(t));
        }
    });

    private static string Canonical(RingReplacement r) => Write(w =>
    {
        w.WriteString("type", WireType.RingReplaced);
        w.WriteString("old_ring", r.OldRing);
        w.WriteString("new_ring", r.NewRing);
    });
}
