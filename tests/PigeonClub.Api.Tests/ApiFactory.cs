using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace PigeonClub.Api.Tests;

/// <summary>The real app with the in-memory event store. A fresh instance per test = a fresh store.</summary>
public sealed class ApiFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Storage", "memory");
        builder.UseSetting("ConnectionStrings:Pigeon", string.Empty);
    }
}

internal static class Http
{
    public static Task<HttpResponseMessage> PostRaw(this HttpClient client, string json) =>
        client.PostAsync("/events", new StringContent(json, Encoding.UTF8, "application/json"));

    public static Task<HttpResponseMessage> PostEvent(this HttpClient client, object evt) =>
        client.PostAsJsonAsync("/events", evt);

    public static async Task<JsonElement> Json(this HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }
}
