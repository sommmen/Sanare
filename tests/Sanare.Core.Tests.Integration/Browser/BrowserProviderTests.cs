using System.Globalization;
using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Integration.Browser;

/// <summary>The contract every browser provider meets, run against each one that is available on this machine.</summary>
[Collection(CloakBrowserCollection.Name)]
public class BrowserProviderTests
{
    public static TheoryData<BrowserBackend> LaunchedBackends =>
        [BrowserBackend.CloakBrowser, BrowserBackend.Scrapling, BrowserBackend.Camoufox];

    public static TheoryData<BrowserBackend> AllBackends =>
        [BrowserBackend.CloakBrowser, BrowserBackend.Scrapling, BrowserBackend.Camoufox, BrowserBackend.External];

    [Theory]
    [MemberData(nameof(AllBackends))]
    public async Task AgentBrowser_ReadsThePageWithoutExposingAutomation(BrowserBackend backend)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await LaunchOrSkipAsync(backend, ct);
        var title = $"Sanare {Guid.NewGuid():N}";
        await using var site = StaticPageServer.StartWithTitle(title);
        var session = $"sanare-test-{Guid.NewGuid():N}";
        string[] Args(params string[] command) => ["--session", session, "--cdp", browser.Endpoint.ToString(), .. command];

        var open = await BrowserTools.RunAsync("agent-browser", Args("open", site.Url.ToString()), ct);
        Assert.SkipWhen(open is null, "agent-browser is not on PATH.");
        try
        {
            Assert.True(open.Value.ExitCode == 0, open.Value.Output);
            var read = await BrowserTools.RunAsync("agent-browser", Args("get", "title"), ct);
            var probe = await BrowserTools.RunAsync("agent-browser", Args("eval", "'webdriver=' + navigator.webdriver"), ct);

            Assert.Contains(title, read!.Value.Output, StringComparison.Ordinal);
            Assert.Contains("webdriver=false", probe!.Value.Output, StringComparison.Ordinal);
        }
        finally
        {
            await BrowserTools.RunAsync("agent-browser", ["--session", session, "close"], CancellationToken.None);
        }
    }

    [Theory]
    [MemberData(nameof(LaunchedBackends))]
    public async Task LaunchAsync_ReportsAnAnsweringLoopbackEndpointThatDisposeCloses(BrowserBackend backend)
    {
        var ct = TestContext.Current.CancellationToken;
        var browser = await LaunchOrSkipAsync(backend, ct);
        try
        {
            Assert.True(browser.Endpoint.IsLoopback, browser.Endpoint.ToString());
            Assert.Equal(backend == BrowserBackend.Camoufox ? BrowserProtocol.WebDriverBiDi : BrowserProtocol.Cdp, browser.Protocol);
            Assert.True(await AcceptsConnectionsAsync(browser.Endpoint, ct), $"{browser.Endpoint} refused connections.");
        }
        finally
        {
            await browser.DisposeAsync();
        }

        Assert.False(await AcceptsConnectionsAsync(browser.Endpoint, ct), $"{browser.Endpoint} still accepts connections after dispose.");
    }

    [Fact]
    public async Task ExternalSession_LeavesTheBrowserRunningOnDispose()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var owner = await LaunchFirstAvailableAsync(ct);

        await using (var external = new ExternalBrowserSession(owner.Endpoint))
        {
            Assert.Equal(owner.Protocol, external.Protocol);
        }

        Assert.True(await AcceptsConnectionsAsync(owner.Endpoint, ct), "Disposing the external session closed the browser.");
    }

    [Fact]
    public async Task Launcher_FallsBackPastBackendsThatCannotStart()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ExternalBrowserSession.EndpointVariable)),
            $"{ExternalBrowserSession.EndpointVariable} is set.");
        var available = await AvailableLaunchedBackendAsync(ct);

        await using var browser = await LaunchFallbackOrSkipAsync(available, ct);

        Assert.Equal(available, BackendOf(browser));
    }

    private static async Task<IBrowserSession> LaunchOrSkipAsync(BrowserBackend backend, CancellationToken ct)
    {
        if (backend == BrowserBackend.External)
        {
            // Stands in for an externally managed browser such as Lightpanda; the owner is disposed with the session.
            var owner = await LaunchFirstAvailableAsync(ct);
            return new OwnedExternalSession(new ExternalBrowserSession(owner.Endpoint), owner);
        }

        await BrowserAvailability.SkipUnlessAvailableAsync(backend, ct);
        return await LaunchInstalledAsync(backend, ct);
    }

    private static async Task<IBrowserSession> LaunchInstalledAsync(BrowserBackend backend, CancellationToken ct) =>
        backend == BrowserBackend.CloakBrowser
            ? await BrowserAvailability.LaunchCloakBrowserOrSkipAsync(ct)
            : await BrowserLauncher.LaunchAsync(backend, cancellationToken: ct);

    private static async Task<IBrowserSession> LaunchFirstAvailableAsync(CancellationToken ct) =>
        await LaunchInstalledAsync(await AvailableLaunchedBackendAsync(ct), ct);

    private static async Task<IBrowserSession> LaunchFallbackOrSkipAsync(BrowserBackend available, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(45);
        while (true)
        {
            try
            {
                return await BrowserLauncher.LaunchAsync([BrowserBackend.External, available], cancellationToken: ct);
            }
            catch (AggregateException exception) when (available == BrowserBackend.CloakBrowser && IsSeatTaken(exception))
            {
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    Assert.Skip($"The CloakBrowser license's session seat stayed taken: {exception.InnerExceptions[^1].Message}");
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }

    private static bool IsSeatTaken(AggregateException exception) =>
        exception.InnerExceptions.Any(failure => failure.InnerException is CloakBrowser.CloakBrowserLicenseError license
            && license.Message.Contains("session limit", StringComparison.OrdinalIgnoreCase));

    private static async Task<BrowserBackend> AvailableLaunchedBackendAsync(CancellationToken ct)
    {
        foreach (var backend in new[] { BrowserBackend.Scrapling, BrowserBackend.Camoufox, BrowserBackend.CloakBrowser })
        {
            if (await BrowserAvailability.IsAvailableAsync(backend, ct))
            {
                return backend;
            }
        }

        Assert.Skip("No browser backend is installed.");
        return default;
    }

    private static BrowserBackend BackendOf(IBrowserSession browser) => browser switch
    {
        CloakBrowserSession => BrowserBackend.CloakBrowser,
        ScraplingBrowserSession => BrowserBackend.Scrapling,
        CamoufoxBrowserSession => BrowserBackend.Camoufox,
        _ => BrowserBackend.External,
    };

    private static async Task<bool> AcceptsConnectionsAsync(Uri endpoint, CancellationToken ct)
    {
        using var client = new System.Net.Sockets.TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await client.ConnectAsync(endpoint.Host, endpoint.Port, timeout.Token);
            return true;
        }
        catch (Exception exception) when (exception is System.Net.Sockets.SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private sealed class OwnedExternalSession(ExternalBrowserSession session, IBrowserSession owner) : IBrowserSession
    {
        public BrowserProtocol Protocol => session.Protocol;

        public Uri Endpoint => session.Endpoint;

        public async ValueTask DisposeAsync()
        {
            await session.DisposeAsync();
            await owner.DisposeAsync();
        }
    }
}

/// <summary>Which browser backends are installed and configured on this machine.</summary>
internal static class BrowserAvailability
{
    private static readonly Lazy<Task<bool>> Scrapling = new(async () => await ScraplingBrowserSession.TryFindChromiumAsync() is not null);
    private static readonly Lazy<Task<bool>> Camoufox = new(() => CamoufoxBrowserSession.IsInstalledAsync());

    public static async Task<bool> IsAvailableAsync(BrowserBackend backend, CancellationToken ct) => backend switch
    {
        BrowserBackend.CloakBrowser => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(BrowserLauncher.CloakBrowserLicenseVariable)),
        BrowserBackend.Scrapling => await Scrapling.Value.WaitAsync(ct),
        BrowserBackend.Camoufox => await Camoufox.Value.WaitAsync(ct),
        _ => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ExternalBrowserSession.EndpointVariable)),
    };

    /// <summary>
    /// Launches CloakBrowser, skipping the test when the license's single seat stays taken. Seats are counted per key on
    /// CloakBrowser's server, so another process using the same key, or a seat not yet released, holds it.
    /// </summary>
    public static async Task<CloakBrowserSession> LaunchCloakBrowserOrSkipAsync(CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(45);
        while (true)
        {
            try
            {
                return await CloakBrowserSession.LaunchAsync(cancellationToken: ct);
            }
            catch (CloakBrowser.CloakBrowserLicenseError exception) when (exception.Message.Contains("session limit", StringComparison.OrdinalIgnoreCase))
            {
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    Assert.Skip($"The CloakBrowser license's session seat stayed taken: {exception.Message}");
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }

    public static async Task SkipUnlessAvailableAsync(BrowserBackend backend, CancellationToken ct) =>
        Assert.SkipUnless(await IsAvailableAsync(backend, ct), backend switch
        {
            BrowserBackend.CloakBrowser => $"{BrowserLauncher.CloakBrowserLicenseVariable} is not set.",
            BrowserBackend.Scrapling => "Scrapling's Chromium is not installed (pip install \"scrapling[fetchers]\" && scrapling install).",
            BrowserBackend.Camoufox => "Camoufox is not installed (pip install \"camoufox[geoip]\" && python -m camoufox fetch).",
            _ => string.Create(CultureInfo.InvariantCulture, $"{ExternalBrowserSession.EndpointVariable} is not set."),
        });
}
