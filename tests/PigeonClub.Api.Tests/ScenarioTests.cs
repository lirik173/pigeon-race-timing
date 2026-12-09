using System.Net;
using System.Text;
using System.Text.Json;

namespace PigeonClub.Api.Tests;

/// <summary>
/// Runs every black-box scenario in <c>tests/scenarios/*.json</c> (SPEC §6) against the real HTTP pipeline with the
/// in-memory store: posts the events in file order (every one must be answered 2xx), then compares each expected race
/// result exactly (<see cref="ScenarioResults.Match"/>). A missing or empty folder fails (<see cref="ScenarioDirectory"/>).
/// </summary>
public class ScenarioTests
{
    public static IEnumerable<object[]> Scenarios() =>
        ScenarioDirectory.JsonFiles().Select(path => new object[] { Path.GetFileName(path) });

    [Fact]
    public void Scenario_folder_is_found_and_holds_scenarios() =>
        Assert.NotEmpty(ScenarioDirectory.JsonFiles());

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task Scenario_results_match_expected(string file)
    {
        var path = ScenarioDirectory.JsonFiles().Single(p => Path.GetFileName(p) == file);
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var root = doc.RootElement;

        await using var factory = new ApiFactory();
        using var client = factory.CreateClient();

        var index = 0;
        foreach (var evt in root.GetProperty("events").EnumerateArray())
        {
            var response = await client.PostAsync("/events", new StringContent(evt.GetRawText(), Encoding.UTF8, "application/json"));
            Assert.True(response.IsSuccessStatusCode, $"{file}: event #{index} got {(int)response.StatusCode}: {evt.GetRawText()}");
            index++;
        }

        var failures = new List<string>();
        foreach (var race in root.GetProperty("expected").EnumerateObject())
        {
            var response = await client.GetAsync($"/races/{Uri.EscapeDataString(race.Name)}/results");
            var body = await response.Content.ReadAsStringAsync();
            if (response.StatusCode != HttpStatusCode.OK)
            {
                failures.Add($"race {race.Name}: HTTP {(int)response.StatusCode} {body}");
                continue;
            }

            var expected = ScenarioResults.Parse(race.Value);
            var actual = ScenarioResults.Parse(JsonDocument.Parse(body).RootElement);
            if (!ScenarioResults.Match(expected, actual))
            {
                var audit = await (await client.GetAsync($"/races/{Uri.EscapeDataString(race.Name)}/audit")).Content.ReadAsStringAsync();
                failures.Add(
                    $"race {race.Name}:\n  expected {ScenarioResults.Show(expected)}\n  actual   {ScenarioResults.Show(actual)}\n  audit {audit}");
            }
        }

        Assert.True(failures.Count == 0, $"{file}:\n" + string.Join("\n", failures));
    }
}
