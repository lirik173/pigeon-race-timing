using System.Net;
using System.Text.Json;

namespace PigeonClub.Api.Tests;

/// <summary>SPEC §3 ingestion rules + SPEC §4.6.</summary>
public class ProtocolTests : IDisposable
{
    private readonly ApiFactory _factory = new();
    private readonly HttpClient _client;

    public ProtocolTests() => _client = _factory.CreateClient();

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private static object RaceEvent(string id = "P1") => new
    {
        type = "race",
        race_id = id,
        release_at = "2026-06-01T06:00:00Z",
        entries = new[] { new { ring = "UA-26-0001", loft_id = "L1" }, new { ring = "UA-26-0002", loft_id = "L2" } },
        distances_m = new Dictionary<string, object> { ["L1"] = 60000, ["L2"] = 45000.5 },
    };

    private static object Arrival(long seq, string clock, string ring = "UA-26-0001", string timer = "L1", string race = "P1") => new
    {
        type = "arrival",
        timer_id = timer,
        seq,
        race_id = race,
        ring,
        clock,
    };

    private async Task<string> Status(object evt)
    {
        var response = await _client.PostEvent(evt);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Json()).GetProperty("status").GetString()!;
    }

    [Fact]
    public async Task Accepted_then_duplicate_is_still_2xx()
    {
        Assert.Equal("accepted", await Status(RaceEvent()));
        Assert.Equal("duplicate", await Status(RaceEvent()));
        Assert.Equal("accepted", await Status(Arrival(1, "2026-06-01T07:00:00Z")));
        Assert.Equal("duplicate", await Status(Arrival(1, "2026-06-01T07:00:00Z")));
        Assert.Equal("accepted", await Status(new { type = "ring_replaced", old_ring = "X", new_ring = "Y" }));
        Assert.Equal("duplicate", await Status(new { type = "ring_replaced", old_ring = "X", new_ring = "Y" }));
    }

    [Fact]
    public async Task Duplicate_with_equivalent_payload_in_other_notation_is_not_a_conflict()
    {
        await Status(RaceEvent());
        Assert.Equal("accepted", await Status(Arrival(1, "2026-06-01T07:00:00Z")));
        // same instant written with an offset and fractional zeros, seq as string, extra field
        var resend = new { type = "arrival", timer_id = "L1", seq = "1", race_id = "P1", ring = "UA-26-0001", clock = "2026-06-01T10:00:00.000+03:00", sent_at = "x" };
        Assert.Equal("duplicate", await Status(resend));

        var audit = await (await _client.GetAsync("/races/P1/audit")).Json();
        Assert.DoesNotContain(audit.GetProperty("findings").EnumerateArray(), f => f.GetProperty("code").GetString() == "CONFLICTING_DUPLICATE");
    }

    [Fact]
    public async Task Conflicting_duplicate_is_2xx_first_write_wins_and_is_audited()
    {
        await Status(RaceEvent());
        await Status(Arrival(1, "2026-06-01T07:00:00Z"));
        Assert.Equal("duplicate", await Status(Arrival(1, "2026-06-01T06:30:00Z")));

        var results = await (await _client.GetAsync("/races/P1/results")).Json();
        Assert.Equal(1000m, results[0].GetProperty("speed_m_per_min").GetDecimal());

        var audit = await (await _client.GetAsync("/races/P1/audit")).Json();
        Assert.Contains(audit.GetProperty("findings").EnumerateArray(), f => f.GetProperty("code").GetString() == "CONFLICTING_DUPLICATE");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{\"type\":\"teleport\"}")]
    [InlineData("{\"race_id\":\"P1\"}")]
    [InlineData("{\"type\":\"arrival\",\"timer_id\":\"L1\",\"seq\":1,\"race_id\":\"P1\",\"ring\":\"R\"}")]
    [InlineData("{\"type\":\"arrival\",\"timer_id\":\"L1\",\"seq\":1,\"race_id\":\"P1\",\"ring\":\"R\",\"clock\":\"yesterday\"}")]
    [InlineData("{\"type\":\"arrival\",\"timer_id\":\"L1\",\"seq\":1.5,\"race_id\":\"P1\",\"ring\":\"R\",\"clock\":\"2026-06-01T07:00:00Z\"}")]
    [InlineData("{\"type\":\"power_on\",\"timer_id\":\"L1\",\"clock\":\"2026-06-01T07:00:00Z\"}")]
    [InlineData("{\"type\":\"clock_check\",\"timer_id\":\"L1\",\"seq\":3,\"clock\":\"2026-06-01T07:00:00Z\"}")]
    [InlineData("{\"type\":\"ring_replaced\",\"old_ring\":\"A\"}")]
    [InlineData("{\"type\":\"race\",\"race_id\":\"P1\",\"release_at\":\"2026-06-01T06:00:00Z\",\"entries\":{},\"distances_m\":{}}")]
    [InlineData("{\"type\":\"race\",\"race_id\":\"P1\",\"release_at\":\"2026-06-01T06:00:00Z\",\"entries\":[],\"distances_m\":{\"L1\":1e400}}")]
    public async Task Garbage_is_400_with_reason(string body)
    {
        var response = await _client.PostRaw(body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace((await response.Json()).GetProperty("reason").GetString()));
    }

    [Fact]
    public async Task Liberal_inputs_are_accepted()
    {
        Assert.Equal("accepted", await Status(new
        {
            type = "race",
            race_id = "LIB",
            release_at = "2026-06-01T09:00:00+03:00",
            entries = new object[] { new { ring = "A", loft_id = 7 } },
            distances_m = new Dictionary<string, object> { ["7"] = "60000.0" },
        }));
        Assert.Equal("accepted", await Status(new { type = "arrival", timer_id = 7, seq = "1", race_id = "LIB", ring = "A", clock = "2026-06-01T07:00:00.123456Z" }));

        // Raw JSON on purpose: a C# 2.0 would be serialised as 2 and never reach the decimal-seq path.
        var decimalSeq = await _client.PostRaw("{\"type\":\"power_on\",\"timer_id\":\"7\",\"seq\":2.0,\"clock\":\"2000-01-01T00:00:00Z\"}");
        Assert.Equal("accepted", (await decimalSeq.Json()).GetProperty("status").GetString());
        Assert.Equal("accepted", await Status(new { type = "clock_check", timer_id = "7", seq = 3, clock = "2000-01-01T01:00:00Z", true_time = "2026-06-01T08:00:00Z" }));

        var results = await (await _client.GetAsync("/races/LIB/results")).Json();
        Assert.Equal("A", results[0].GetProperty("ring").GetString());
        Assert.Equal(999.97m, results[0].GetProperty("speed_m_per_min").GetDecimal());
    }

    [Fact]
    public async Task Arrival_for_unknown_race_ring_or_timer_is_accepted()
    {
        Assert.Equal("accepted", await Status(Arrival(1, "2026-06-01T07:00:00Z", ring: "NOBODY", timer: "NOWHERE", race: "NEVER")));
    }

    [Fact]
    public async Task Unknown_race_is_404()
    {
        await Status(Arrival(1, "2026-06-01T07:00:00Z", race: "GHOST"));
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/races/GHOST/results")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/races/GHOST/audit")).StatusCode);
    }

    [Fact]
    public async Task Known_race_with_no_finishers_is_200_empty_array()
    {
        await Status(RaceEvent());
        var response = await _client.GetAsync("/races/P1/results");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("[]", (await response.Content.ReadAsStringAsync()).Trim());
    }

    [Fact]
    public async Task Results_have_exact_json_shape()
    {
        await Status(RaceEvent());
        await Status(Arrival(1, "2026-06-01T07:00:00Z"));
        await Status(Arrival(1, "2026-06-01T06:45:00Z", ring: "UA-26-0002", timer: "L2"));

        var response = await _client.GetAsync("/races/P1/results");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("application/json", response.Content.Headers.ContentType!.ToString());
        var root = await response.Json();

        Assert.Equal(JsonValueKind.Array, root.ValueKind);
        Assert.Equal(2, root.GetArrayLength());
        foreach (var item in root.EnumerateArray())
        {
            Assert.Equal(["ring", "speed_m_per_min"], item.EnumerateObject().Select(p => p.Name).ToArray());
            Assert.Equal(JsonValueKind.String, item.GetProperty("ring").ValueKind);
            Assert.Equal(JsonValueKind.Number, item.GetProperty("speed_m_per_min").ValueKind);
        }

        // 45000.5 m in 2700 s = 1000.0111 → 1000.01 ; 60000 m in 3600 s = 1000
        Assert.Equal("UA-26-0002", root[0].GetProperty("ring").GetString());
        Assert.Equal(1000.01m, root[0].GetProperty("speed_m_per_min").GetDecimal());
        Assert.Equal("UA-26-0001", root[1].GetProperty("ring").GetString());
        Assert.Equal(1000m, root[1].GetProperty("speed_m_per_min").GetDecimal());
    }

    [Fact]
    public async Task Late_ring_replacement_changes_results_retroactively()
    {
        await Status(RaceEvent());
        await Status(Arrival(1, "2026-06-01T07:00:00Z", ring: "UA-26-9999"));
        Assert.Equal("[]", (await (await _client.GetAsync("/races/P1/results")).Content.ReadAsStringAsync()).Trim());

        await Status(new { type = "ring_replaced", old_ring = "UA-26-0001", new_ring = "UA-26-9999" });
        var results = await (await _client.GetAsync("/races/P1/results")).Json();
        Assert.Equal("UA-26-0001", results[0].GetProperty("ring").GetString());
    }

    [Fact]
    public async Task Concurrent_duplicate_posts_never_fail()
    {
        await Status(RaceEvent());
        var tasks = Enumerable.Range(0, 64).Select(_ => _client.PostEvent(Arrival(5, "2026-06-01T07:00:00Z"))).ToList();
        var responses = await Task.WhenAll(tasks);
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var statuses = await Task.WhenAll(responses.Select(async r => (await r.Json()).GetProperty("status").GetString()));
        Assert.Single(statuses, s => s == "accepted");
    }

    [Fact]
    public async Task Races_list_and_health()
    {
        await Status(RaceEvent());
        await Status(Arrival(1, "2026-06-01T07:00:00Z"));

        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/health")).StatusCode);
        var races = await (await _client.GetAsync("/races")).Json();
        var race = Assert.Single(races.EnumerateArray());
        Assert.Equal("P1", race.GetProperty("race_id").GetString());
        Assert.Equal(2, race.GetProperty("entries").GetInt32());
        Assert.Equal(1, race.GetProperty("finished").GetInt32());
    }

    [Fact]
    public async Task Audit_explains_entries()
    {
        await Status(RaceEvent());
        await Status(Arrival(1, "2026-06-01T07:00:00Z"));
        var audit = await (await _client.GetAsync("/races/P1/audit")).Json();

        Assert.Equal("P1", audit.GetProperty("race_id").GetString());
        var entries = audit.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal("finished", entries[0].GetProperty("status").GetString());
        Assert.Equal(1000m, entries[0].GetProperty("finish").GetProperty("speed_m_per_min").GetDecimal());
        Assert.Equal("not_arrived", entries[1].GetProperty("status").GetString());
    }
}
