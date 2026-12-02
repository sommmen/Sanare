using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Playwright;
using Sanare.Core.Throttling;

namespace Sanare.Core.Browser;

/// <summary>
/// Applies a <see cref="HostRateLimiter"/> to every page navigation in a Chromium browser, whoever drives it: Playwright
/// code in this process and out-of-process CDP clients such as agent-browser alike.
/// </summary>
/// <remarks>
/// <para>
/// The throttle enables CDP request interception on the browser target, so each document request (top-level pages and
/// frames) is paused before it leaves the browser. A request is held until its host's next turn; one that would have to
/// wait longer than <see cref="RateLimitOptions.MaxHold"/> because the host is backing off is answered locally with a
/// 429 page carrying <c>Retry-After</c>, without contacting the site. Every document response is reported to the
/// limiter, so a 429, 403 or 5xx from any surface pauses the host for all of them.
/// </para>
/// <para>
/// Subresources (scripts, images, XHR) are not paced; they belong to a page load that was already paced.
/// Playwright's own request routing (<c>RouteAsync</c>) also uses interception and should not be combined with this.
/// </para>
/// </remarks>
public sealed class BrowserThrottle : IAsyncDisposable
{
    private readonly ICDPSession _cdp;
    private readonly CancellationTokenSource _stop = new();
    private IPlaywright? _ownedPlaywright;
    private IBrowser? _ownedBrowser;

    private BrowserThrottle(ICDPSession cdp, HostRateLimiter limiter)
    {
        _cdp = cdp;
        Limiter = limiter;
    }

    /// <summary>Gets the limiter deciding when each host may be contacted.</summary>
    public HostRateLimiter Limiter { get; }

    /// <summary>Starts throttling navigations in <paramref name="browser"/>.</summary>
    /// <param name="browser">A Chromium browser; it stays connected and owned by the caller.</param>
    /// <param name="limiter">The limiter to apply; share one instance between browsers that visit the same sites.</param>
    public static async Task<BrowserThrottle> AttachAsync(IBrowser browser, HostRateLimiter limiter)
    {
        ArgumentNullException.ThrowIfNull(browser);
        ArgumentNullException.ThrowIfNull(limiter);

        var cdp = await browser.NewBrowserCDPSessionAsync().ConfigureAwait(false);
        var throttle = new BrowserThrottle(cdp, limiter);
        cdp.Event("Fetch.requestPaused").OnEvent += throttle.OnRequestPaused;
        await cdp.SendAsync("Fetch.enable", new Dictionary<string, object>
        {
            ["patterns"] = new object[]
            {
                new Dictionary<string, object> { ["urlPattern"] = "*", ["resourceType"] = "Document", ["requestStage"] = "Request" },
                new Dictionary<string, object> { ["urlPattern"] = "*", ["resourceType"] = "Document", ["requestStage"] = "Response" },
            },
        }).ConfigureAwait(false);
        return throttle;
    }

    /// <summary>
    /// Starts throttling navigations in the browser at <paramref name="session"/>'s endpoint, over a CDP connection the
    /// throttle owns and closes on dispose. The browser itself keeps running.
    /// </summary>
    /// <exception cref="NotSupportedException">The session does not speak CDP.</exception>
    public static async Task<BrowserThrottle> AttachAsync(IBrowserSession session, HostRateLimiter limiter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(limiter);
        if (session.Protocol != BrowserProtocol.Cdp)
        {
            throw new NotSupportedException($"Throttling needs a CDP browser; {session.GetType().Name} speaks {session.Protocol}.");
        }

        var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        IBrowser? browser = null;
        try
        {
            browser = await playwright.Chromium.ConnectOverCDPAsync(session.Endpoint.ToString())
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            var throttle = await AttachAsync(browser, limiter).ConfigureAwait(false);
            throttle._ownedPlaywright = playwright;
            throttle._ownedBrowser = browser;
            return throttle;
        }
        catch
        {
            if (browser is not null)
            {
                await browser.DisposeAsync().ConfigureAwait(false);
            }

            playwright.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Navigates <paramref name="page"/> to <paramref name="url"/> and, when the response is a 429, 403 or 5xx, waits out
    /// the host's backoff and tries again, up to <see cref="RateLimitOptions.MaxRetries"/> times.
    /// </summary>
    /// <returns>The last navigation's response; it still carries the failing status when every retry failed.</returns>
    public async Task<IResponse?> GotoAsync(IPage page, Uri url, PageGotoOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(url);

        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await page.GotoAsync(url.ToString(), options).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (response is null || !HostRateLimiter.IsThrottleStatus(response.Status) || attempt >= Limiter.Options.MaxRetries)
            {
                return response;
            }

            await Limiter.WaitForCooldownAsync(url, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Stops throttling; navigations already held are released.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested)
        {
            return;
        }

        // The token source is not disposed: late CDP events may still read its token.
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await _cdp.SendAsync("Fetch.disable").ConfigureAwait(false);
            await _cdp.DetachAsync().ConfigureAwait(false);
        }
        catch (PlaywrightException)
        {
        }

        if (_ownedBrowser is not null)
        {
            // Disconnecting from a CDP browser leaves the browser itself running; its session owns that.
            try
            {
                await _ownedBrowser.DisposeAsync().ConfigureAwait(false);
            }
            catch (PlaywrightException)
            {
            }
        }

        _ownedPlaywright?.Dispose();
    }

    internal static byte[] RateLimitedPage(Uri url, TimeSpan retryAfter) => Encoding.UTF8.GetBytes(
        $"<!doctype html><html><head><title>429 Rate limited</title></head><body><h1>429 Rate limited</h1>" +
        $"<p>Sanare paused requests to {System.Net.WebUtility.HtmlEncode(url.Host)} because the site asked it to slow down. " +
        $"Retry after {RetrySeconds(retryAfter)} seconds.</p></body></html>");

    // Keyed by limiter so throttles sharing one limiter agree on which hosts are backing off.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<HostRateLimiter, System.Collections.Concurrent.ConcurrentDictionary<string, bool>> BackingOff = new();

    private bool IsBackingOff(Uri url) => BackingOff.TryGetValue(Limiter, out var hosts) && hosts.ContainsKey(HostRateLimiter.HostKey(url));

    private void SetBackingOff(Uri url, bool backingOff)
    {
        var hosts = BackingOff.GetOrCreateValue(Limiter);
        if (backingOff)
        {
            hosts[HostRateLimiter.HostKey(url)] = true;
        }
        else
        {
            hosts.TryRemove(HostRateLimiter.HostKey(url), out _);
        }
    }

    private static int RetrySeconds(TimeSpan retryAfter) => (int)Math.Ceiling(retryAfter.TotalSeconds);

    private static string? Header(JsonElement headers, string name)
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

    // CDP events arrive on Playwright's dispatcher; an async void handler keeps a held request from blocking the others.
    private async void OnRequestPaused(object? sender, JsonElement? args)
    {
        if (args is not { } paused)
        {
            return;
        }

        var requestId = paused.GetProperty("requestId").GetString()!;
        try
        {
            await HandleAsync(requestId, paused).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A paused request must always be released, or the page hangs until its navigation times out.
            await TrySendAsync("Fetch.continueRequest", new() { ["requestId"] = requestId }).ConfigureAwait(false);
        }
    }

    private async Task HandleAsync(string requestId, JsonElement paused)
    {
        var continueRequest = new Dictionary<string, object> { ["requestId"] = requestId };
        if (!Uri.TryCreate(paused.GetProperty("request").GetProperty("url").GetString(), UriKind.Absolute, out var url)
            || url.Scheme is not ("http" or "https"))
        {
            await TrySendAsync("Fetch.continueRequest", continueRequest).ConfigureAwait(false);
            return;
        }

        if (paused.TryGetProperty("responseStatusCode", out var status))
        {
            var retryAfter = paused.TryGetProperty("responseHeaders", out var headers) ? Header(headers, "Retry-After") : null;
            var backoff = Limiter.RecordResponse(url, status.GetInt32(), retryAfter);
            SetBackingOff(url, backoff is not null);
            await TrySendAsync("Fetch.continueRequest", continueRequest).ConfigureAwait(false);
            return;
        }

        // Only a host that answered with a throttle status is answered locally; an ordinary pacing queue just waits its turn.
        var reserved = Limiter.TryReserve(url, Limiter.Options.MaxHold, out var wait)
            || (!IsBackingOff(url) && Limiter.TryReserve(url, TimeSpan.MaxValue, out wait));
        if (reserved)
        {
            try
            {
                await Task.Delay(wait, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            await TrySendAsync("Fetch.continueRequest", continueRequest).ConfigureAwait(false);
            return;
        }

        var cooldown = Limiter.Cooldown(url);
        await TrySendAsync("Fetch.fulfillRequest", new()
        {
            ["requestId"] = requestId,
            ["responseCode"] = 429,
            ["responseHeaders"] = new object[]
            {
                new Dictionary<string, object> { ["name"] = "Content-Type", ["value"] = "text/html; charset=utf-8" },
                new Dictionary<string, object> { ["name"] = "Retry-After", ["value"] = RetrySeconds(cooldown).ToString(CultureInfo.InvariantCulture) },
            },
            ["body"] = Convert.ToBase64String(RateLimitedPage(url, cooldown)),
        }).ConfigureAwait(false);
    }

    private async Task TrySendAsync(string method, Dictionary<string, object> parameters)
    {
        try
        {
            await _cdp.SendAsync(method, parameters).ConfigureAwait(false);
        }
        catch (PlaywrightException)
        {
            // The request's target closed, or the throttle was detached, while the request was held.
        }
    }
}
