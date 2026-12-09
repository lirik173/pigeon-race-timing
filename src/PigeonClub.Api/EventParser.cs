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
/// Validates protocol events (SPEC §3 "Ingestion rules"). Liberal in what it accepts:
/// ids may be strings or numbers, <c>seq</c> may be a numeric string, distances int/float/numeric string,
/// timestamps any ISO 8601 with Z or an offset (no offset → UTC), fractional seconds allowed.
/// Unknown extra fields are ignored (and are not part of the canonical form, so they never cause a conflict).
/// </summary>
public static class EventParser
{
    public static IncomingEvent Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new EventFormatException("event must be a JSON object");
        }

        var type = RequiredString(root, "type").Trim().ToLowerInvariant();
        return type switch
        {
            "race" => ParseRace(root),
            "arrival" => Timer(TimerEvent.Arrival(
                RequiredId(root, "timer_id"),
                RequiredSeq(root),
                RequiredTime(root, "clock"),
                RequiredId(root, "race_id"),
                RequiredId(root, "ring"))),
            "power_on" => Timer(TimerEvent.PowerOn(
                RequiredId(root, "timer_id"),
                RequiredSeq(root),
                RequiredTime(root, "clock"))),
            "clock_check" => Timer(TimerEvent.ClockCheck(
                RequiredId(root, "timer_id"),
                RequiredSeq(root),
                RequiredTime(root, "clock"),
                RequiredTime(root, "true_time"))),
            "ring_replaced" => Ring(new RingReplacement(RequiredId(root, "old_ring"), RequiredId(root, "new_ring"))),
            _ => throw new EventFormatException($"unknown event type '{type}'"),
        };
    }

    public static IncomingEvent Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Parse(doc.RootElement);
    }

    private static IncomingRace ParseRace(JsonElement root)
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
            distances[prop.Name] = Number(prop.Value, $"distances_m.{prop.Name}");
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

        return el.GetString()!;
    }

    /// <summary>An identifier: a non-empty string, or a number taken by its literal text.</summary>
    private static string RequiredId(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el))
        {
            throw new EventFormatException($"missing field '{name}'");
        }

        var value = el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.GetRawText(),
            _ => null,
        };

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new EventFormatException($"field '{name}' must be a non-empty string");
        }

        return value;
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
                 && long.TryParse(el.GetString()!.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s))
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

    private static decimal Number(JsonElement el, string name)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out var d))
        {
            return Normalize(d);
        }

        if (el.ValueKind == JsonValueKind.String
            && decimal.TryParse(el.GetString()!.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
        {
            return Normalize(s);
        }

        throw new EventFormatException($"field '{name}' must be a number");
    }

    /// <summary>Strips trailing zeros so 1000 and 1000.0 have one canonical form.</summary>
    private static decimal Normalize(decimal d) => d / 1.0000000000000000000000000000m;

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
        w.WriteString("type", "race");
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
        w.WriteString("type", e.Type switch
        {
            TimerEventType.Arrival => "arrival",
            TimerEventType.PowerOn => "power_on",
            _ => "clock_check",
        });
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
        w.WriteString("type", "ring_replaced");
        w.WriteString("old_ring", r.OldRing);
        w.WriteString("new_ring", r.NewRing);
    });
}
