using System.Net;
using System.Net.Sockets;
using CloakBrowser;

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
    public static async Task<CloakBrowserSession> LaunchAsync(bool headless = true)
    {
        var port = FreeLoopbackPort();
        var browser = await CloakLauncher.LaunchAsync(new LaunchOptions
        {
            Headless = headless,
            Args = [$"--remote-debugging-port={port}"],
        }).ConfigureAwait(false);

        return new CloakBrowserSession(browser, port);
    }

    /// <summary>Closes the browser, releasing the CloakBrowser session.</summary>
    public async ValueTask DisposeAsync() => await _browser.DisposeAsync().ConfigureAwait(false);

    private static int FreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
