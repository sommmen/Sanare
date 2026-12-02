using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Playwright;
using Sanare.Core.Browser;
using Sanare.Core.Throttling;

namespace Sanare.Core.Tests.Integration.Throttling;

/// <summary>
/// Playwright's Chromium with a DevTools port and a <see cref="BrowserThrottle"/> attached over its endpoint: the same
/// wiring as <see cref="ScraplingBrowserSession"/>, without needing Scrapling or a CloakBrowser license.
/// </summary>
internal sealed class ThrottledChromium : IAsyncDisposable
{
    private readonly IPlaywright _playwright;

    private ThrottledChromium(IPlaywright playwright, IBrowser browser, BrowserThrottle throttle, Uri cdpEndpoint)
    {
        _playwright = playwright;
        Browser = browser;
        Throttle = throttle;
        CdpEndpoint = cdpEndpoint;
    }

    public IBrowser Browser { get; }

    public BrowserThrottle Throttle { get; }

    public Uri CdpEndpoint { get; }

    public IBrowserSession Session => new ExternalBrowserSession(CdpEndpoint);

    public static async Task<ThrottledChromium> LaunchAsync(RateLimitOptions options)
    {
        var port = FreeLoopbackPort();
        var playwright = await Playwright.CreateAsync();
        try
        {
            var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true, Args = [$"--remote-debugging-port={port}"] });
            var endpoint = new Uri($"http://127.0.0.1:{port}");
            var throttle = await BrowserThrottle.AttachAsync(new ExternalBrowserSession(endpoint), new HostRateLimiter(options));
            return new ThrottledChromium(playwright, browser, throttle, endpoint);
        }
        catch
        {
            playwright.Dispose();
            throw;
        }
    }

    public static void SkipUnlessAgentBrowserInstalled()
    {
        var found = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(directory => new[] { "agent-browser", "agent-browser.cmd", "agent-browser.exe" }
                .Any(name => File.Exists(Path.Combine(directory, name))));
        Assert.SkipUnless(found, "The agent-browser CLI is not on PATH.");
    }

    /// <summary>Runs an agent-browser CLI command attached to this browser over CDP, the way the MCP server attaches.</summary>
    public async Task<string> AgentBrowserAsync(string session, CancellationToken cancellationToken, params string[] args)
    {
        string[] command = ["--cdp", CdpEndpoint.ToString(), "--session", session, .. args];
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", ["/d", "/c", "agent-browser", .. command])
            : new ProcessStartInfo("agent-browser", command);
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return await output + await error;
    }

    public async ValueTask DisposeAsync()
    {
        await Throttle.DisposeAsync();
        await Browser.DisposeAsync();
        _playwright.Dispose();
    }

    private static int FreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
