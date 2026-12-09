using System.Text.Json;

namespace PigeonClub.Api.Tests;

/// <summary>The scenario comparison itself must be able to fail (code review #9).</summary>
public class ScenarioResultsTests
{
    private static IReadOnlyList<(string Ring, decimal Speed)> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return ScenarioResults.Parse(doc.RootElement);
    }

    [Fact]
    public void Unrounded_speed_never_matches()
    {
        Assert.False(ScenarioResults.Match(Parse("[{\"ring\":\"A\",\"speed_m_per_min\":1240.13}]"), Parse("[{\"ring\":\"A\",\"speed_m_per_min\":1240.125}]")));
        Assert.False(ScenarioResults.Match(Parse("[{\"ring\":\"A\",\"speed_m_per_min\":1240.125}]"), Parse("[{\"ring\":\"A\",\"speed_m_per_min\":1240.125}]")));
    }

    [Fact]
    public void Equal_json_numbers_match_regardless_of_trailing_zeros()
    {
        Assert.True(ScenarioResults.Match(Parse("[{\"ring\":\"A\",\"speed_m_per_min\":1000}]"), Parse("[{\"ring\":\"A\",\"speed_m_per_min\":1000.00}]")));
    }

    [Fact]
    public void Different_order_or_missing_bird_does_not_match()
    {
        var expected = Parse("[{\"ring\":\"A\",\"speed_m_per_min\":2},{\"ring\":\"B\",\"speed_m_per_min\":1}]");
        Assert.False(ScenarioResults.Match(expected, Parse("[{\"ring\":\"B\",\"speed_m_per_min\":1},{\"ring\":\"A\",\"speed_m_per_min\":2}]")));
        Assert.False(ScenarioResults.Match(expected, Parse("[{\"ring\":\"A\",\"speed_m_per_min\":2}]")));
    }
}
