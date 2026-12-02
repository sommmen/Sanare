using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Integration.Browser;

public class ScraplingBrowserSessionTests
{
    private static readonly HttpClient Http = new();

    [Fact]
    public async Task LaunchAsync_RunsSeveralBrowsersSideBySide()
    {
        var ct = TestContext.Current.CancellationToken;
        await BrowserAvailability.SkipUnlessAvailableAsync(BrowserBackend.Scrapling, ct);

        await using var first = await ScraplingBrowserSession.LaunchAsync(cancellationToken: ct);
        await using var second = await ScraplingBrowserSession.LaunchAsync(cancellationToken: ct);

        Assert.NotEqual(first.CdpPort, second.CdpPort);
        foreach (var browser in new[] { first, second })
        {
            var version = await Http.GetStringAsync(new Uri(browser.Endpoint, "json/version"), ct);
            Assert.Contains("webSocketDebuggerUrl", version, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task DisposeAsync_ClosesTheDevToolsEndpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        await BrowserAvailability.SkipUnlessAvailableAsync(BrowserBackend.Scrapling, ct);

        var browser = await ScraplingBrowserSession.LaunchAsync(cancellationToken: ct);
        await browser.DisposeAsync();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<Exception>(() => Http.GetStringAsync(new Uri(browser.Endpoint, "json/version"), timeout.Token));
    }

    [Fact]
    public async Task AgentBrowser_ConnectsToTheBrowserByPort()
    {
        var ct = TestContext.Current.CancellationToken;
        await BrowserAvailability.SkipUnlessAvailableAsync(BrowserBackend.Scrapling, ct);
        var title = $"Sanare {Guid.NewGuid():N}";
        await using var site = StaticPageServer.StartWithTitle(title);
        await using var browser = await ScraplingBrowserSession.LaunchAsync(cancellationToken: ct);
        var session = $"sanare-test-{Guid.NewGuid():N}";

        var agentBrowser = await BrowserAvailability.AgentBrowserOrSkipAsync(ct);
        var connect = await BrowserTools.RunAsync(agentBrowser, ["--session", session, "connect", browser.CdpPort.ToString(System.Globalization.CultureInfo.InvariantCulture)], ct);
        try
        {
            Assert.True(connect!.Value.ExitCode == 0, connect.Value.Output);
            var open = await BrowserTools.RunAsync(agentBrowser, ["--session", session, "open", site.Url.ToString()], ct);
            Assert.True(open!.Value.ExitCode == 0, open.Value.Output);
            var read = await BrowserTools.RunAsync(agentBrowser, ["--session", session, "get", "title"], ct);

            Assert.Contains(title, read!.Value.Output, StringComparison.Ordinal);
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

    [Fact]
    public async Task ScraplingRemoteSession_FetchesThroughTheBrowser()
    {
        var ct = TestContext.Current.CancellationToken;
        await BrowserAvailability.SkipUnlessAvailableAsync(BrowserBackend.Scrapling, ct);
        var title = $"Sanare {Guid.NewGuid():N}";
        await using var site = StaticPageServer.StartWithTitle(title);
        await using var browser = await ScraplingBrowserSession.LaunchAsync(cancellationToken: ct);
        const string script = """
            import sys
            from scrapling.fetchers import RemoteSession
            with RemoteSession(cdp_url=sys.argv[1]) as session:
                page = session.fetch(sys.argv[2])
                print(page.css("title::text").get())
            """;

        var python = await BrowserTooling.EnsureScraplingAsync(ct);
        var result = await BrowserTools.RunAsync(python, ["-c", script, browser.Endpoint.ToString(), site.Url.ToString()], ct);

        Assert.NotNull(result);
        Assert.True(result.Value.ExitCode == 0, result.Value.Output);
        Assert.Contains(title, result.Value.Output, StringComparison.Ordinal);
    }
}
