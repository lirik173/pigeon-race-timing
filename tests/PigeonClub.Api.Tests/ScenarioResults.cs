using System.Globalization;
using System.Text.Json;

namespace PigeonClub.Api.Tests;

/// <summary>
/// How a scenario's <c>expected</c> list is compared with the app's answer (code review #9): same rings in the same
/// order, speeds equal as JSON numbers (1000 equals 1000.00), and the app must have rounded to two decimals
/// (1240.125 never matches anything).
/// </summary>
internal static class ScenarioResults
{
    private const int SpeedDecimals = 2;

    public static IReadOnlyList<(string Ring, decimal Speed)> Parse(JsonElement array) =>
        array.EnumerateArray()
            .Select(e => (e.GetProperty("ring").GetString()!, e.GetProperty("speed_m_per_min").GetDecimal()))
            .ToList();

    public static bool Match(IReadOnlyList<(string Ring, decimal Speed)> expected, IReadOnlyList<(string Ring, decimal Speed)> actual) =>
        actual.All(a => decimal.Round(a.Speed, SpeedDecimals) == a.Speed)
        && expected.Count == actual.Count
        && expected.Zip(actual).All(p => string.Equals(p.First.Ring, p.Second.Ring, StringComparison.Ordinal) && p.First.Speed == p.Second.Speed);

    public static string Show(IReadOnlyList<(string Ring, decimal Speed)> results) =>
        string.Join(", ", results.Select(r => r.Ring + "=" + r.Speed.ToString(CultureInfo.InvariantCulture)));
}
