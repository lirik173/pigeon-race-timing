using System.Text.Json;

namespace PigeonClub.Api.Tests;

/// <summary>
/// SPEC §4.0: a stored event is always readable. Ingestion rules may tighten (the id byte limit came after rows were
/// already stored), so decoding a stored body must not re-apply them.
/// </summary>
public class EventParserTests
{
    private const int IdBytesOverTheLimit = 600;
    private static readonly string LongId = new('x', IdBytesOverTheLimit);

    [Theory]
    [InlineData("{\"type\":\"race\",\"race_id\":\"@\",\"release_at\":\"2026-06-01T06:00:00.0000000Z\",\"entries\":[{\"ring\":\"@\",\"loft_id\":\"@\"}],\"distances_m\":{\"@\":60000}}")]
    [InlineData("{\"type\":\"arrival\",\"timer_id\":\"@\",\"seq\":1,\"clock\":\"2026-06-01T07:00:00.0000000Z\",\"race_id\":\"@\",\"ring\":\"@\"}")]
    [InlineData("{\"type\":\"ring_replaced\",\"old_ring\":\"@\",\"new_ring\":\"@\"}")]
    public void Rule_4_0_a_600_byte_id_is_rejected_at_ingestion_and_returned_when_decoding_a_stored_body(string template)
    {
        var body = template.Replace("@", LongId, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(body);
        var rejected = Assert.Throws<EventFormatException>(() => EventParser.ParseIncoming(doc.RootElement));
        Assert.Contains("bytes", rejected.Message, StringComparison.Ordinal);

        Assert.Equal(body, EventParser.DecodeStored(body).CanonicalJson);
    }
}
