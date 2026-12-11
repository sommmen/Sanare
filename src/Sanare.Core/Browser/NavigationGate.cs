using System.Text;
using System.Text.Json;
using Sanare.Core.Throttling;

namespace Sanare.Core.Browser;

/// <summary>The navigation admission rules shared by every browser throttle, whatever protocol intercepts the requests.</summary>
internal static class NavigationGate
{
    /// <summary>Marks a 429 a throttle answered itself, which the site never sent and so must not be reported back to the limiter.</summary>
    public const string LocalHeader = "x-sanare-paced";

    /// <summary>The CDP <c>Fetch.enable</c> patterns that pause every document request before it leaves the browser and every document response before it is delivered.</summary>
    public static readonly object[] DocumentPatterns =
    [
        new Dictionary<string, object> { ["urlPattern"] = "*", ["resourceType"] = "Document", ["requestStage"] = "Request" },
        new Dictionary<string, object> { ["urlPattern"] = "*", ["resourceType"] = "Document", ["requestStage"] = "Response" },
    ];

    /// <summary>A navigation that must be answered locally with a 429 because its host is paused for <paramref name="Cooldown"/>.</summary>
    public readonly record struct Refusal(Uri Url, TimeSpan Cooldown);

    /// <summary>
    /// Applies the limiter to one CDP <c>Fetch.requestPaused</c> event for a document: reports a response-stage pause to the
    /// limiter, and holds a request-stage pause until its host's turn.
    /// </summary>
    /// <returns><see langword="null"/> when the request must simply be continued; otherwise the refusal to answer it with.</returns>
    public static async Task<Refusal?> ResolvePausedAsync(HostRateLimiter limiter, JsonElement paused, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(paused.GetProperty("request").GetProperty("url").GetString(), UriKind.Absolute, out var url)
            || url.Scheme is not ("http" or "https"))
        {
            return null;
        }

        if (paused.TryGetProperty("responseStatusCode", out var status))
        {
            var headers = paused.TryGetProperty("responseHeaders", out var found) ? found : default;
            if (Header(headers, LocalHeader) is null)
            {
                Record(limiter, url, status.GetInt32(), Header(headers, "Retry-After"));
            }

            return null;
        }

        // A failed load has no status to record and must not claim another turn.
        if (paused.TryGetProperty("responseErrorReason", out _))
        {
            return null;
        }

        return await AdmitAsync(limiter, url, cancellationToken).ConfigureAwait(false) is { } cooldown ? new Refusal(url, cooldown) : null;
    }

    public static string? Header(JsonElement headers, string name)
    {
        if (headers.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var header in headers.EnumerateArray())
        {
            if (string.Equals(header.GetProperty("name").GetString(), name, StringComparison.OrdinalIgnoreCase))
            {
                return header.GetProperty("value").GetString();
            }
        }

        return null;
    }

    /// <summary>Reports a document response to <paramref name="limiter"/>.</summary>
    public static void Record(HostRateLimiter limiter, Uri url, int statusCode, string? retryAfter) =>
        limiter.RecordResponse(url, statusCode, retryAfter);

    /// <summary>
    /// Holds a navigation until its host's turn.
    /// </summary>
    /// <returns>
    /// <see langword="null"/> when the navigation may proceed; otherwise how long the host is still paused, and the
    /// navigation must be answered locally with a 429.
    /// </returns>
    public static async Task<TimeSpan?> AdmitAsync(HostRateLimiter limiter, Uri url, CancellationToken cancellationToken)
    {
        // Only a server-requested pause is bounded by MaxHold; an ordinary pacing queue just waits its turn.
        if (!limiter.TryReserveUnlessPaused(url, limiter.Options.MaxHold, out var wait))
        {
            return limiter.Cooldown(url);
        }

        try
        {
            await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        return null;
    }

    public static byte[] RateLimitedPage(Uri url, TimeSpan retryAfter) => Encoding.UTF8.GetBytes(
        $"<!doctype html><html><head><title>429 Rate limited</title></head><body><h1>429 Rate limited</h1>" +
        $"<p>Sanare paused requests to {System.Net.WebUtility.HtmlEncode(url.Host)} because the site asked it to slow down. " +
        $"Retry after {RetrySeconds(retryAfter)} seconds.</p></body></html>");

    public static int RetrySeconds(TimeSpan retryAfter) => (int)Math.Ceiling(retryAfter.TotalSeconds);
}
