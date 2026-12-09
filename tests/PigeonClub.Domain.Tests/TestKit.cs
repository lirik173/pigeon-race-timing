using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using PigeonClub.Domain;

namespace PigeonClub.Domain.Tests;

internal static class TestKit
{
    public static readonly DateTimeOffset Release = At("06:00:00");

    /// <summary>A time on race day 2026-06-01 (UTC), e.g. <c>At("07:00:00")</c> or <c>At("07:00:00.5")</c>.</summary>
    public static DateTimeOffset At(string time) =>
        DateTimeOffset.Parse($"2026-06-01T{time}Z", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    public static DateTimeOffset Day(string iso) =>
        DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    /// <summary>Race R1: bird A at loft L1 (60 km), bird B at loft L2 (30 km), released 06:00:00.</summary>
    public static Race Race(
        string raceId = "R1",
        IReadOnlyList<Entry>? entries = null,
        IReadOnlyDictionary<string, decimal>? distances = null,
        DateTimeOffset? release = null) =>
        new(
            raceId,
            release ?? Release,
            entries ?? [new Entry("A", "L1"), new Entry("B", "L2")],
            distances ?? new Dictionary<string, decimal> { ["L1"] = 60000m, ["L2"] = 30000m });

    public static TimerEvent Arr(string timer, long seq, DateTimeOffset clock, string ring, string race = "R1") =>
        TimerEvent.Arrival(timer, seq, clock, race, ring);

    public static TimerEvent Pow(string timer, long seq, DateTimeOffset clock) => TimerEvent.PowerOn(timer, seq, clock);

    public static TimerEvent Chk(string timer, long seq, DateTimeOffset clock, DateTimeOffset trueTime) =>
        TimerEvent.ClockCheck(timer, seq, clock, trueTime);

    public static RaceReport Compute(
        Race race,
        IEnumerable<TimerEvent> events,
        IEnumerable<RingReplacement>? replacements = null,
        IEnumerable<Conflict>? conflicts = null) =>
        RaceCalculator.Compute(race, events.ToList(), (replacements ?? []).ToList(), (conflicts ?? []).ToList());

    public static (string Ring, decimal Speed)[] Results(RaceReport report) =>
        report.Results.Select(r => (r.Ring, r.SpeedMPerMin)).ToArray();

    public static EntryReport EntryOf(RaceReport report, string ring) => report.Entries.Single(e => e.Ring == ring);

    public static IReadOnlyList<Finding> Findings(RaceReport report, string code) =>
        report.Findings.Where(f => f.Code == code).ToList();

    public static string Ignored(RaceReport report, string timer, long seq) =>
        report.IgnoredArrivals.Single(i => i.Arrival.TimerId == timer && i.Arrival.Seq == seq).Reason;

    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Serialize(RaceReport report) => JsonSerializer.Serialize(report, Json);
}
