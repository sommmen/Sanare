using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Throttling;
using Sanare.Core.Tests.Integration.Throttling;

namespace Sanare.Core.Tests.Integration.Browser;

/// <summary>
/// Runs the real <c>lightpanda serve</c>. Nothing is downloaded: the tests skip unless <c>SANARE_LIGHTPANDA_PATH</c> names a
/// Lightpanda executable (or wrapper), which is how CI and Windows machines skip them.
/// </summary>
public class LightpandaBrowserSessionTests
{
    private const string TitleScript = """
        await Page.GotoAsync(Url);
        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["title"] = await Page.TitleAsync() });
        """;

    [Fact]
    public async Task LaunchAsync_ServesAnAnsweringLoopbackEndpointThatDisposeCloses()
    {
        var ct = TestContext.Current.CancellationToken;
        SkipUnlessAvailable();

        var browser = await LightpandaBrowserSession.LaunchAsync(cancellationToken: ct);
        try
        {
            Assert.True(browser.Endpoint.IsLoopback, browser.Endpoint.ToString());
            Assert.Equal(BrowserProtocol.Cdp, browser.Protocol);
            Assert.Equal(BrowserBackend.Lightpanda, BrowserLauncher.BackendOf(browser));
            Assert.Contains("Lightpanda", await new HttpClient().GetStringAsync(new Uri(browser.Endpoint, "json/version"), ct), StringComparison.Ordinal);
        }
        finally
        {
            await browser.DisposeAsync();
        }

        // A Windows wrapper (WSL) ends only its own process, not the Linux one behind it.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Disposing a wrapper does not stop the Linux process it started.");
        Assert.False(await AcceptsConnectionsAsync(browser.Endpoint, ct), $"{browser.Endpoint} still accepts connections after dispose.");
    }

    [Fact]
    public async Task RunScriptAsync_ReadsAPageOverCdpAndPacesItsNavigationsPerHost()
    {
        var ct = TestContext.Current.CancellationToken;
        SkipUnlessAvailable();
        SkipWhenBrowserCannotReachThisMachine();
        var title = $"Sanare {Guid.NewGuid():N}";
        await using var site = StaticPageServer.StartWithTitle(title);
        var limiter = new HostRateLimiter(new RateLimitOptions { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        await using var browser = await LightpandaBrowserSession.LaunchAsync(limiter, cancellationToken: ct);
        await using var runner = new PlaywrightScriptRunner(browser, TextChallengeDetector.Default, limiter);

        var run = await runner.RunScriptAsync(TitleScript, site.Url, SchemaJson.Parse("""{"type":"object"}"""), cancellationToken: ct);

        Assert.Equal(title, run.Data.GetProperty("title").GetString());
        Assert.Equal(BrowserBackend.Lightpanda, run.Backend);
        Assert.True(limiter.GetStatistics(site.Url).Requests > 0, "The navigation did not go through the rate limiter.");
    }

    [Fact]
    public async Task RunScriptAsync_EscalatesAChallengeServedToLightpandaToTheNextBackend()
    {
        var ct = TestContext.Current.CancellationToken;
        SkipUnlessAvailable();
        SkipWhenBrowserCannotReachThisMachine();
        await BrowserAvailability.SkipUnlessAvailableAsync(BrowserBackend.Scrapling, ct);
        var title = $"Sanare {Guid.NewGuid():N}";
        await using var site = StaticPageServer.Start(string.Empty);
        var served = 0;
        site.PageFor = path => path != "/" || Interlocked.Increment(ref served) == 1
            ? "<!doctype html><html><head><title>Just a moment...</title></head><body>Checking your browser</body></html>"
            : $"<!doctype html><html><head><title>{title}</title></head><body>ok</body></html>";
        var limiter = new HostRateLimiter(new RateLimitOptions { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        await using var lightpanda = await LightpandaBrowserSession.LaunchAsync(limiter, cancellationToken: ct);
        await using var runner = EscalatingScriptRunner.For(lightpanda, [BrowserBackend.Lightpanda, BrowserBackend.Scrapling], headless: true, limiter, TextChallengeDetector.Default);

        var run = await runner.RunScriptAsync(TitleScript, site.Url, SchemaJson.Parse("""{"type":"object"}"""), cancellationToken: ct);

        Assert.Equal(BrowserBackend.Scrapling, run.Backend);
        Assert.Equal(title, run.Data.GetProperty("title").GetString());
        Assert.Equal(1, limiter.GetStatistics(site.Url).Escalations);
    }

    [Fact]
    public async Task AgentBrowser_NavigationsArePacedAndA429PausesTheHostForScripts()
    {
        var ct = TestContext.Current.CancellationToken;
        SkipUnlessAvailable();
        SkipWhenBrowserCannotReachThisMachine();
        var agentBrowser = await BrowserAvailability.AgentBrowserOrSkipAsync(ct);
        await using var site = ScriptedSite.Start();
        site.Then(200).Then(429, "60");
        var limiter = new HostRateLimiter(new RateLimitOptions { MinDelay = TimeSpan.FromSeconds(1), Jitter = TimeSpan.Zero });
        await using var browser = await LightpandaBrowserSession.LaunchAsync(limiter, cancellationToken: ct);
        var session = $"sanare-test-{Guid.NewGuid():N}";

        try
        {
            var connect = await BrowserTools.RunAsync(agentBrowser, ["--session", session, "connect", browser.CdpPort.ToString(System.Globalization.CultureInfo.InvariantCulture)], ct);
            Assert.True(connect!.Value.ExitCode == 0, connect.Value.Output);
            foreach (var page in new[] { "one", "two", "three" })
            {
                var open = await BrowserTools.RunAsync(agentBrowser, ["--session", session, "open", site.Page(page).ToString()], ct);
                Assert.True(open!.Value.ExitCode == 0, open.Value.Output);
            }

            Assert.Equal(["/one", "/two"], site.Hits.Select(hit => hit.Path));
            Assert.True(site.Gaps().Single() >= TimeSpan.FromMilliseconds(800), $"The two navigations reached the site {site.Gaps().Single()} apart.");
            Assert.True(limiter.Cooldown(site.Url) > TimeSpan.FromSeconds(30), "The 429 agent-browser saw did not pause the host.");
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await BrowserTools.RunAsync(agentBrowser, ["--session", session, "close"], cleanup.Token);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private static void SkipUnlessAvailable() =>
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable(LightpandaBrowserSession.ExecutablePathVariable) is { Length: > 0 } path && File.Exists(path),
            $"{LightpandaBrowserSession.ExecutablePathVariable} does not name a Lightpanda executable (there is no Windows build; CI never downloads one).");

    private static void SkipWhenBrowserCannotReachThisMachine() =>
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Lightpanda only runs through a WSL wrapper on Windows, which cannot reach this test's loopback page server.");

    private static async Task<bool> AcceptsConnectionsAsync(Uri endpoint, CancellationToken ct)
    {
        using var client = new System.Net.Sockets.TcpClient();
        try
        {
            await client.ConnectAsync(endpoint.Host, endpoint.Port, ct);
            return true;
        }
        catch (System.Net.Sockets.SocketException)
        {
            return false;
        }
    }
}
