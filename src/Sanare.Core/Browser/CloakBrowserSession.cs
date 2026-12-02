using System.Net;
using System.Net.Sockets;
using CloakBrowser;
using Microsoft.Playwright;
using Sanare.Core.Throttling;

namespace Sanare.Core.Browser;

/// <summary>
/// A running CloakBrowser (stealth Chromium) instance that exposes a Chrome DevTools Protocol endpoint, so
/// out-of-process tools such as agent-browser can drive it.
/// </summary>
/// <remarks>
/// CloakBrowser reads its license key from <c>CLOAKBROWSER_LICENSE_KEY</c> and downloads its Chromium build on first
/// launch. The free tier allows one session at a time, so dispose the session promptly to free it. Every page
/// navigation is paced per host by a <see cref="BrowserThrottle"/>, whichever client drives the browser.
/// </remarks>
public sealed class CloakBrowserSession : IAsyncDisposable
{
    private readonly CloakBrowserHandle _browser;

    private CloakBrowserSession(CloakBrowserHandle browser, int cdpPort)
    {
        _browser = browser;
        CdpPort = cdpPort;
    }

    /// <summary>Gets the Playwright browser, for scripted navigation alongside agents.</summary>
    public IBrowser Browser => _browser.Browser;

    /// <summary>Gets the throttle pacing every navigation in this browser, from Playwright and agent-browser alike.</summary>
    public BrowserThrottle? Throttle { get; private set; }

    /// <summary>Gets the loopback port the browser's DevTools endpoint listens on.</summary>
    public int CdpPort { get; }

    /// <summary>Gets the DevTools HTTP endpoint, for example <c>http://127.0.0.1:9222</c>.</summary>
    public Uri CdpEndpoint => new($"http://127.0.0.1:{CdpPort}");

    /// <summary>Launches CloakBrowser with a DevTools endpoint on a free loopback port.</summary>
    /// <param name="headless">Whether to run without a window.</param>
    /// <param name="rateLimiter">
    /// The per-host limiter every navigation goes through; a new one with <see cref="RateLimitOptions.Default"/> when
    /// omitted. Share one instance between sessions that visit the same sites.
    /// </param>
    /// <param name="cancellationToken">Cancels waiting for the DevTools endpoint.</param>
    /// <exception cref="InvalidOperationException">The browser started but its DevTools endpoint never answered.</exception>
    public static async Task<CloakBrowserSession> LaunchAsync(
        bool headless = true,
        HostRateLimiter? rateLimiter = null,
        CancellationToken cancellationToken = default)
    {
        var port = FreeLoopbackPort();
        var browser = await CloakLauncher.LaunchAsync(new LaunchOptions
        {
            Headless = headless,
            Args = [$"--remote-debugging-port={port}"],
        }).ConfigureAwait(false);

        var session = new CloakBrowserSession(browser, port);
        try
        {
            // The port is released before Chromium binds it, so confirm the endpoint really is this browser's.
            await session.WaitForDevToolsAsync(cancellationToken).ConfigureAwait(false);
            session.Throttle = await BrowserThrottle.AttachAsync(browser.RawBrowser, rateLimiter ?? new HostRateLimiter()).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Closes the browser, releasing the CloakBrowser session.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Throttle is not null)
        {
            await Throttle.DisposeAsync().ConfigureAwait(false);
        }

        await _browser.DisposeAsync().ConfigureAwait(false);
    }

    private async Task WaitForDevToolsAsync(CancellationToken cancellationToken)
    {
        var expected = _browser.Browser.Version;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);

        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                var version = await http.GetStringAsync(new Uri(CdpEndpoint, "json/version"), cancellationToken).ConfigureAwait(false);
                if (version.Contains(expected, StringComparison.Ordinal))
                {
                    return;
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException($"CloakBrowser's DevTools endpoint did not answer at {CdpEndpoint}.");
    }

    private static int FreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
