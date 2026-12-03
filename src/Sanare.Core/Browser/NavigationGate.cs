using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using Sanare.Core.Throttling;

namespace Sanare.Core.Browser;

/// <summary>The navigation admission rules shared by every browser throttle, whatever protocol intercepts the requests.</summary>
internal static class NavigationGate
{
    // Keyed by limiter so throttles sharing one limiter agree on which hosts are backing off.
    private static readonly ConditionalWeakTable<HostRateLimiter, ConcurrentDictionary<string, bool>> BackingOff = new();

    /// <summary>Reports a document response to <paramref name="limiter"/> and remembers whether its host is now backing off.</summary>
    public static void Record(HostRateLimiter limiter, Uri url, int statusCode, string? retryAfter)
    {
        var backoff = limiter.RecordResponse(url, statusCode, retryAfter);
        var hosts = BackingOff.GetOrCreateValue(limiter);
        if (backoff is not null)
        {
            hosts[HostRateLimiter.HostKey(url)] = true;
        }
        else
        {
            hosts.TryRemove(HostRateLimiter.HostKey(url), out _);
        }
    }

    /// <summary>
    /// Holds a navigation until its host's turn.
    /// </summary>
    /// <returns>
    /// <see langword="null"/> when the navigation may proceed; otherwise how long the host is still paused, and the
    /// navigation must be answered locally with a 429.
    /// </returns>
    public static async Task<TimeSpan?> AdmitAsync(HostRateLimiter limiter, Uri url, CancellationToken cancellationToken)
    {
        // Only a host that answered with a throttle status is answered locally; an ordinary pacing queue just waits its turn.
        var reserved = limiter.TryReserve(url, limiter.Options.MaxHold, out var wait)
            || (!IsBackingOff(limiter, url) && limiter.TryReserve(url, TimeSpan.MaxValue, out wait));
        if (!reserved)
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

    private static bool IsBackingOff(HostRateLimiter limiter, Uri url) =>
        BackingOff.TryGetValue(limiter, out var hosts) && hosts.ContainsKey(HostRateLimiter.HostKey(url));
}
