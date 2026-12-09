using System.Text.Json.Serialization;
using PigeonClub.Domain;

namespace PigeonClub.Api;

/// <summary>Exact result shape from docs/TASK.md: <c>{"ring": "...", "speed_m_per_min": 1234.56}</c>.</summary>
internal sealed record ResultDto(
    [property: JsonPropertyName("ring")] string Ring,
    [property: JsonPropertyName("speed_m_per_min")] decimal SpeedMPerMin)
{
    public static ResultDto From(RaceResult r) => new(r.Ring, DecimalText.TrimTrailingZeros(r.SpeedMPerMin));
}
