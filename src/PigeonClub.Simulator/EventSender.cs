using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace PigeonClub.Simulator;

public enum PostOutcome { Accepted, Rejected, Failed }

public sealed record PostResult(PostOutcome Outcome, int StatusCode, string Body, int Attempts);

/// <summary>
/// POST /events with at-least-once delivery: on a network error, timeout, 5xx, 408 or 429 the same event is sent
/// again (the sender retries after an error or timeout). Other 4xx are final.
/// </summary>
public sealed class EventSender(HttpClient http, string baseUrl, int maxAttempts, Func<int, TimeSpan> backoff, TextWriter? log = null)
{
    private readonly string _eventsUrl = baseUrl.TrimEnd('/') + "/events";

    public static TimeSpan DefaultBackoff(int attempt) =>
        TimeSpan.FromMilliseconds(Math.Min(10_000, 200 * Math.Pow(2, Math.Min(attempt - 1, 10))));

    public async Task<PostResult> PostAsync(JsonObject ev, CancellationToken ct = default)
    {
        string payload = ev.ToJsonString();
        int status = 0;
        string body = "";
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var resp = await http.PostAsync(_eventsUrl, content, ct);
                status = (int)resp.StatusCode;
                body = await resp.Content.ReadAsStringAsync(ct);
                if (resp.IsSuccessStatusCode) return new PostResult(PostOutcome.Accepted, status, body, attempt);
                bool retryable = status >= 500 || resp.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests;
                if (!retryable) return new PostResult(PostOutcome.Rejected, status, body, attempt);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                status = 0;
                body = ex.Message;
            }
            if (maxAttempts > 0 && attempt >= maxAttempts) return new PostResult(PostOutcome.Failed, status, body, attempt);
            if (attempt == 1 || attempt % 10 == 0)
                log?.WriteLine($"retrying POST /events (attempt {attempt}, last status {status}): {Trim(body)}");
            await Task.Delay(backoff(attempt), ct);
        }
    }

    internal static string Trim(string s) => s.Length > 200 ? s[..200] + "…" : s;
}
