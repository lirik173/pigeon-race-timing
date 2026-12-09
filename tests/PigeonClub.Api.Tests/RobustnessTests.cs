using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PigeonClub.Domain;

namespace PigeonClub.Api.Tests;

/// <summary>
/// SPEC §4.0 totality over HTTP, and the ingestion findings of the code review (#3–#6) and the red team (P1–P3, P5):
/// no input may turn <c>/results</c>, <c>/audit</c> or <c>/races</c> into a 5xx.
/// </summary>
public class RobustnessTests : IDisposable
{
    private readonly ApiFactory _factory = new();
    private readonly HttpClient _client;

    public RobustnessTests() => _client = _factory.CreateClient();

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private static object RaceEvent(string id, object? distances = null) => new
    {
        type = "race",
        race_id = id,
        release_at = "2026-06-01T06:00:00Z",
        entries = new[] { new { ring = id + "-A", loft_id = "L1" }, new { ring = id + "-B", loft_id = "L2" } },
        distances_m = distances ?? new Dictionary<string, object> { ["L1"] = 60000, ["L2"] = 30000 },
    };

    private async Task<string> Accepted(object evt)
    {
        var response = await _client.PostEvent(evt);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Json()).GetProperty("status").GetString()!;
    }

    [Fact]
    public async Task Rule_4_0_poisoned_timer_and_absurd_distance_never_make_results_audit_or_races_5xx()
    {
        // Red-team P1 (clock_check offset that overflows DateTimeOffset) and code review #2 (distance * 60 overflows).
        await Accepted(RaceEvent("OVP"));
        await Accepted(new { type = "power_on", timer_id = "OVP-T", seq = 1, clock = "0001-01-01T00:00:00Z" });
        await Accepted(new { type = "arrival", timer_id = "OVP-T", seq = 2, race_id = "OVP", ring = "OVP-A", clock = "9999-12-31T00:00:00Z" });
        await Accepted(new { type = "clock_check", timer_id = "OVP-T", seq = 3, clock = "0001-01-01T00:00:01Z", true_time = "9999-12-31T23:59:59Z" });
        await Accepted(new { type = "arrival", timer_id = "OVP-T2", seq = 1, race_id = "OVP", ring = "OVP-B", clock = "2026-06-01T07:00:00Z" });

        await Accepted(RaceEvent("BIG", new Dictionary<string, object> { ["L1"] = decimal.MaxValue, ["L2"] = 30000 }));
        await Accepted(new { type = "arrival", timer_id = "BIG-T", seq = 1, race_id = "BIG", ring = "BIG-A", clock = "2026-06-01T07:00:00Z" });

        foreach (var url in new[] { "/races/OVP/results", "/races/OVP/audit", "/races/BIG/results", "/races/BIG/audit", "/races" })
        {
            Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync(url)).StatusCode);
        }

        var results = await (await _client.GetAsync("/races/OVP/results")).Json();
        Assert.Equal("OVP-B", Assert.Single(results.EnumerateArray()).GetProperty("ring").GetString());
        var audit = await (await _client.GetAsync("/races/BIG/audit")).Json();
        Assert.Contains(audit.GetProperty("findings").EnumerateArray(), f => f.GetProperty("code").GetString() == FindingCode.ValueOutOfRange);
        Assert.Equal(2, (await (await _client.GetAsync("/races")).Json()).GetArrayLength());
    }

    [Theory]
    [InlineData("{\"type\":\"arrival\",\"timer_id\":\"L1\",\"seq\":1,\"race_id\":\"P1\",\"ring\":\"A\\u0000\",\"clock\":\"2026-06-01T07:00:00Z\"}")]
    [InlineData("{\"type\":\"arrival\",\"timer_id\":\"L1\",\"seq\":1,\"race_id\":\"P1\",\"ring\":\"\\ud800\",\"clock\":\"2026-06-01T07:00:00Z\"}")]
    [InlineData("{\"type\":\"arrival\",\"timer_id\":\"L1\\u0000\",\"seq\":1,\"race_id\":\"P1\",\"ring\":\"A\",\"clock\":\"2026-06-01T07:00:00Z\"}")]
    [InlineData("{\"type\":\"arri\\udc00val\",\"timer_id\":\"L1\",\"seq\":1,\"race_id\":\"P1\",\"ring\":\"A\",\"clock\":\"2026-06-01T07:00:00Z\"}")]
    [InlineData("{\"type\":\"race\",\"race_id\":\"P\\u0000\",\"release_at\":\"2026-06-01T06:00:00Z\",\"entries\":[],\"distances_m\":{}}")]
    [InlineData("{\"type\":\"race\",\"race_id\":\"P1\",\"release_at\":\"2026-06-01T06:00:00Z\",\"entries\":[],\"distances_m\":{\"L\\u0000\":1}}")]
    [InlineData("{\"type\":\"race\",\"race_id\":\"P1\",\"release_at\":\"2026-06-01T06:00:00Z\",\"entries\":[],\"distances_m\":{\"\\ud800\":1}}")]
    [InlineData("{\"type\":\"ring_replaced\",\"old_ring\":\"A\",\"new_ring\":\"\\udfff\"}")]
    public async Task Nul_or_lone_surrogate_in_a_stored_string_is_400_not_500(string body)
    {
        var response = await _client.PostRaw(body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace((await response.Json()).GetProperty("reason").GetString()));
    }

    // Final review #4: a long key exceeded Postgres' B-tree row limit and answered 500 (the in-memory store hides it).
    [Theory]
    [InlineData("{\"type\":\"arrival\",\"timer_id\":\"@\",\"seq\":1,\"race_id\":\"P1\",\"ring\":\"A\",\"clock\":\"2026-06-01T07:00:00Z\"}")]
    [InlineData("{\"type\":\"arrival\",\"timer_id\":\"L1\",\"seq\":1,\"race_id\":\"@\",\"ring\":\"A\",\"clock\":\"2026-06-01T07:00:00Z\"}")]
    [InlineData("{\"type\":\"arrival\",\"timer_id\":\"L1\",\"seq\":1,\"race_id\":\"P1\",\"ring\":\"@\",\"clock\":\"2026-06-01T07:00:00Z\"}")]
    [InlineData("{\"type\":\"power_on\",\"timer_id\":\"@\",\"seq\":1,\"clock\":\"2026-06-01T07:00:00Z\"}")]
    [InlineData("{\"type\":\"clock_check\",\"timer_id\":\"@\",\"seq\":1,\"clock\":\"2026-06-01T07:00:00Z\",\"true_time\":\"2026-06-01T07:00:00Z\"}")]
    [InlineData("{\"type\":\"race\",\"race_id\":\"@\",\"release_at\":\"2026-06-01T06:00:00Z\",\"entries\":[],\"distances_m\":{}}")]
    [InlineData("{\"type\":\"race\",\"race_id\":\"P1\",\"release_at\":\"2026-06-01T06:00:00Z\",\"entries\":[{\"ring\":\"@\",\"loft_id\":\"L1\"}],\"distances_m\":{}}")]
    [InlineData("{\"type\":\"race\",\"race_id\":\"P1\",\"release_at\":\"2026-06-01T06:00:00Z\",\"entries\":[{\"ring\":\"A\",\"loft_id\":\"@\"}],\"distances_m\":{}}")]
    [InlineData("{\"type\":\"race\",\"race_id\":\"P1\",\"release_at\":\"2026-06-01T06:00:00Z\",\"entries\":[],\"distances_m\":{\"@\":1}}")]
    [InlineData("{\"type\":\"ring_replaced\",\"old_ring\":\"@\",\"new_ring\":\"B\"}")]
    [InlineData("{\"type\":\"ring_replaced\",\"old_ring\":\"A\",\"new_ring\":\"@\"}")]
    public async Task Rule_4_0_an_id_over_MaxIdBytes_is_400_and_one_of_exactly_MaxIdBytes_is_accepted(string template)
    {
        var tooLong = await _client.PostRaw(template.Replace("@", new string('x', EventParser.MaxIdBytes + 1), StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Contains("bytes", (await tooLong.Json()).GetProperty("reason").GetString(), StringComparison.Ordinal);

        var longest = await _client.PostRaw(template.Replace("@", new string('x', EventParser.MaxIdBytes), StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.OK, longest.StatusCode);
    }

    // The limit counts UTF-8 bytes, not characters: a CJK character takes 3 bytes in the index row.
    private const char Cjk = '中';

    [Fact]
    public async Task Rule_4_0_a_200_character_cjk_id_of_600_bytes_is_400()
    {
        var response = await _client.PostEvent(new { type = "power_on", timer_id = new string(Cjk, 200), seq = 1, clock = "2026-06-01T07:00:00Z" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("bytes", (await response.Json()).GetProperty("reason").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rule_4_0_two_170_character_cjk_rings_of_510_bytes_each_are_accepted()
    {
        Assert.Equal("accepted", await Accepted(new { type = "ring_replaced", old_ring = new string(Cjk, 170), new_ring = "B" + new string(Cjk, 169) }));
    }

    [Fact]
    public async Task Null_or_non_numeric_distance_keeps_the_race_and_only_that_loft_has_no_distance()
    {
        Assert.Equal("accepted", await Accepted(new
        {
            type = "race",
            race_id = "ND",
            release_at = "2026-06-01T06:00:00Z",
            entries = new[] { new { ring = "ND-A", loft_id = "L1" }, new { ring = "ND-B", loft_id = "L2" }, new { ring = "ND-C", loft_id = "L3" } },
            distances_m = new Dictionary<string, object?> { ["L1"] = 60000, ["L2"] = null, ["L3"] = "far" },
        }));
        await Accepted(new { type = "arrival", timer_id = "ND-T", seq = 1, race_id = "ND", ring = "ND-A", clock = "2026-06-01T07:00:00Z" });
        await Accepted(new { type = "arrival", timer_id = "ND-T", seq = 2, race_id = "ND", ring = "ND-B", clock = "2026-06-01T07:00:00Z" });

        var results = await (await _client.GetAsync("/races/ND/results")).Json();
        Assert.Equal("ND-A", Assert.Single(results.EnumerateArray()).GetProperty("ring").GetString());
        var entries = (await (await _client.GetAsync("/races/ND/audit")).Json()).GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal(["finished", "no_distance", "no_distance"], entries.Select(e => e.GetProperty("status").GetString()));
    }

    [Theory]
    [InlineData("{\"type\":\"race\",\"race_id\":\"P1\",\"release_at\":\"2026-06-01T06:00:00Z\",\"entries\":[{\"ring\":\"A\",\"loft_id\":\"L1\"},{}],\"distances_m\":{}}")]
    [InlineData("{\"type\":\"race\",\"race_id\":\"P1\",\"release_at\":\"2026-06-01T06:00:00Z\",\"entries\":[{\"ring\":\"A\"}],\"distances_m\":{}}")]
    [InlineData("{\"type\":\"race\",\"race_id\":\"P1\",\"release_at\":\"2026-06-01T06:00:00Z\",\"entries\":[{\"ring\":null,\"loft_id\":\"L1\"}],\"distances_m\":{}}")]
    public async Task Entry_without_ring_or_loft_id_is_still_400(string body)
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostRaw(body)).StatusCode);
    }

    [Theory]
    [InlineData("\"race_id\":null,")]
    [InlineData("")]
    [InlineData("\"race_id\":\"\",")]
    [InlineData("\"race_id\":\"   \",")]
    public async Task Arrival_without_race_id_is_accepted_stored_and_never_counts(string raceIdField)
    {
        await Accepted(RaceEvent("NR"));
        var body = "{\"type\":\"arrival\",\"timer_id\":\"L1\",\"seq\":1," + raceIdField + "\"ring\":\"NR-A\",\"clock\":\"2026-06-01T07:00:00Z\"}";

        var first = await _client.PostRaw(body);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("accepted", (await first.Json()).GetProperty("status").GetString());
        Assert.Equal("duplicate", (await (await _client.PostRaw(body)).Json()).GetProperty("status").GetString());

        Assert.Equal("[]", (await (await _client.GetAsync("/races/NR/results")).Content.ReadAsStringAsync()).Trim());
    }

    [Fact]
    public async Task Race_id_with_a_slash_is_retrievable_encoded_or_raw_and_suffix_routing_stays_correct()
    {
        await Accepted(RaceEvent("RV/3"));
        await Accepted(RaceEvent("RV"));
        await Accepted(new { type = "arrival", timer_id = "RV3-T", seq = 1, race_id = "RV/3", ring = "RV/3-A", clock = "2026-06-01T07:00:00Z" });
        await Accepted(new { type = "arrival", timer_id = "RV-T", seq = 1, race_id = "RV", ring = "RV-B", clock = "2026-06-01T07:00:00Z" });

        foreach (var url in new[] { "/races/RV%2F3/results", "/races/RV%2f3/results", "/races/RV/3/results", "/races/RV/3/results/" })
        {
            var response = await _client.GetAsync(url);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("RV/3-A", (await response.Json())[0].GetProperty("ring").GetString());
        }

        Assert.Equal("RV/3", (await (await _client.GetAsync("/races/RV%2F3/audit")).Json()).GetProperty("race_id").GetString());
        Assert.Equal("RV-B", (await (await _client.GetAsync("/races/RV/results")).Json())[0].GetProperty("ring").GetString());

        var missing = await _client.GetAsync("/races/RV%2F9/results");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("RV/9", (await missing.Json()).GetProperty("race_id").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/races/RV/3/standings")).StatusCode);
    }

    [Fact]
    public async Task Audit_reports_home_timer_known_per_entry_and_the_store_supplies_loft_named_timers()
    {
        // Timer L1 never reported for this race; the store must still load it so Domain can see A's home timer (§4.3).
        await Accepted(RaceEvent("HT"));
        await Accepted(new { type = "arrival", timer_id = "L1", seq = 1, race_id = "OTHER", ring = "Q", clock = "2026-05-01T07:00:00Z" });
        await Accepted(new { type = "arrival", timer_id = "T-A", seq = 1, race_id = "HT", ring = "HT-A", clock = "2026-06-01T07:00:00Z" });
        await Accepted(new { type = "arrival", timer_id = "T-B", seq = 1, race_id = "HT", ring = "HT-B", clock = "2026-06-01T07:00:00Z" });

        var audit = await (await _client.GetAsync("/races/HT/audit")).Json();
        Assert.False(audit.TryGetProperty("loft_filter_applied", out _));
        var entries = audit.GetProperty("entries").EnumerateArray().ToList();
        Assert.True(entries[0].GetProperty("home_timer_known").GetBoolean());
        Assert.False(entries[1].GetProperty("home_timer_known").GetBoolean());
        Assert.Contains(audit.GetProperty("ignored_arrivals").EnumerateArray(), i => i.GetProperty("reason").GetString() == "foreign_loft");

        var results = await (await _client.GetAsync("/races/HT/results")).Json();
        Assert.Equal("HT-B", Assert.Single(results.EnumerateArray()).GetProperty("ring").GetString());
    }

    [Fact]
    public async Task Db_unavailable_is_503_with_retry_after_not_a_bare_500()
    {
        await using var factory = new ApiFactory().WithWebHostBuilder(b =>
            b.ConfigureTestServices(s => s.AddSingleton<IEventStore, UnreachableStore>()));
        using var client = factory.CreateClient();

        var post = await client.PostEvent(RaceEvent("DOWN"));
        var get = await client.GetAsync("/races/DOWN/results");
        var list = await client.GetAsync("/races");

        foreach (var response in new[] { post, get, list })
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.NotNull(response.Headers.RetryAfter);
        }
    }

    /// <summary>A store whose database is down: every call fails the way Npgsql fails on a refused connection.</summary>
    private sealed class UnreachableStore : IEventStore
    {
        private static Exception Down() => new NpgsqlException("connection refused", new SocketException((int)SocketError.ConnectionRefused));

        public Task InitializeAsync(CancellationToken ct) => Task.CompletedTask;

        public Task<bool> PingAsync(CancellationToken ct) => Task.FromResult(false);

        public Task<AppendOutcome> AppendAsync(IncomingEvent incoming, CancellationToken ct) => throw Down();

        public Task<Race?> GetRaceAsync(string raceId, CancellationToken ct) => throw Down();

        public Task<IReadOnlyList<Race>> ListRacesAsync(int limit, CancellationToken ct) => throw Down();

        public Task<IReadOnlyList<TimerEvent>> GetTimerEventsForRaceAsync(string raceId, IReadOnlyCollection<string> extraTimerIds, CancellationToken ct) => throw Down();

        public Task<IReadOnlyList<RingReplacement>> GetRingReplacementsAsync(CancellationToken ct) => throw Down();

        public Task<IReadOnlyList<Conflict>> GetConflictsAsync(string raceId, IReadOnlyCollection<string> timerIds, CancellationToken ct) => throw Down();
    }
}
