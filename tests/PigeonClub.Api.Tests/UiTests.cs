using System.Net;

namespace PigeonClub.Api.Tests;

/// <summary>SPEC §5 "GET / (UI)": the audit page is served from the app itself, with no external dependencies.</summary>
public class UiTests
{
    [Fact]
    public async Task Root_serves_the_dependency_free_audit_page()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("/races/${encodeURIComponent(state.race)}/audit", html);
        Assert.DoesNotContain("<script src=", html);
        Assert.DoesNotContain("<link ", html);
        Assert.DoesNotContain("https://", html);
    }

    [Fact]
    public async Task Json_endpoints_are_unchanged_next_to_the_page()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/races")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/races/NOPE/audit")).StatusCode);
    }
}
