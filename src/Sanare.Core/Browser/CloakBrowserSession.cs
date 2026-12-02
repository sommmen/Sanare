using CloakBrowser;
using Microsoft.Playwright;

namespace Sanare.Core.Browser;

/// <summary>
/// A running CloakBrowser (stealth Chromium) instance that exposes a Chrome DevTools Protocol endpoint, so
/// out-of-process tools such as agent-browser can drive it.
/// </summary>
/// <remarks>
/// CloakBrowser reads its license key from <c>CLOAKBROWSER_LICENSE_KEY</c> and downloads its Chromium build on first
/// launch. The free tier allows one session at a time, so dispose the session promptly to free it; use
/// <see cref="ScraplingBrowserSession"/> when more browsers are needed.
/// </remarks>
public sealed class CloakBrowserSession : IBrowserSession
{
    private readonly CloakBrowserHandle _browser;

    private CloakBrowserSession(CloakBrowserHandle browser, int cdpPort)
    {
        _browser = browser;
        CdpPort = cdpPort;
    }

    /// <inheritdoc />
    public int CdpPort { get; }

    /// <inheritdoc />
    public Uri CdpEndpoint => DevTools.Endpoint(CdpPort);

    /// <summary>Launches CloakBrowser with a DevTools endpoint on a free loopback port.</summary>
    /// <exception cref="InvalidOperationException">The browser started but its DevTools endpoint never answered.</exception>
    public static async Task<CloakBrowserSession> LaunchAsync(bool headless = true, CancellationToken cancellationToken = default)
    {
        var port = DevTools.FreeLoopbackPort();
        var browser = await CloakLauncher.LaunchAsync(new LaunchOptions
        {
            Headless = headless,
            Args = [$"--remote-debugging-port={port}"],
        }).ConfigureAwait(false);

        var session = new CloakBrowserSession(browser, port);
        try
        {
            // The port is released before Chromium binds it, so confirm the endpoint really is this browser's.
            var expected = browser.Browser.Version;
            await DevTools.WaitForEndpointAsync(
                session.CdpEndpoint,
                version => version.Contains(expected, StringComparison.Ordinal),
                "CloakBrowser",
                TimeSpan.FromSeconds(10),
                cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public Task<IBrowserContext> NewContextAsync() => _browser.NewContextAsync();

    /// <summary>Closes the browser, releasing the CloakBrowser session.</summary>
    public async ValueTask DisposeAsync() => await _browser.DisposeAsync().ConfigureAwait(false);
}
