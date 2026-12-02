using System.Net;
using System.Net.Sockets;
using CloakBrowser;
using Microsoft.Playwright;

namespace Sanare.Core.Browser;

/// <summary>
/// A running CloakBrowser (stealth Chromium) instance that exposes a Chrome DevTools Protocol endpoint, so
/// out-of-process tools such as agent-browser can drive it.
/// </summary>
/// <remarks>
/// CloakBrowser reads its license key from <c>CLOAKBROWSER_LICENSE_KEY</c> and downloads its Chromium build on first
/// launch. The free tier allows one session at a time, so dispose the session promptly to free it.
/// </remarks>
public sealed class CloakBrowserSession : IAsyncDisposable
{
    private readonly CloakBrowserHandle _browser;

    private CloakBrowserSession(CloakBrowserHandle browser, int cdpPort)
    {
        _browser = browser;
        CdpPort = cdpPort;
    }

    /// <summary>Gets the loopback port the browser's DevTools endpoint listens on.</summary>
    public int CdpPort { get; }

    /// <summary>Gets the DevTools HTTP endpoint, for example <c>http://127.0.0.1:9222</c>.</summary>
    public Uri CdpEndpoint => new($"http://127.0.0.1:{CdpPort}");

    /// <summary>Launches CloakBrowser with a DevTools endpoint on a free loopback port.</summary>
    /// <exception cref="InvalidOperationException">The browser started but its DevTools endpoint never answered.</exception>
    public static async Task<CloakBrowserSession> LaunchAsync(bool headless = true, CancellationToken cancellationToken = default)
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
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Opens an isolated browser context (own cookies and storage) for in-process Playwright use.</summary>
    public Task<IBrowserContext> NewContextAsync() => _browser.NewContextAsync();

    /// <summary>Closes the browser, releasing the CloakBrowser session.</summary>
    public async ValueTask DisposeAsync() => await _browser.DisposeAsync().ConfigureAwait(false);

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
