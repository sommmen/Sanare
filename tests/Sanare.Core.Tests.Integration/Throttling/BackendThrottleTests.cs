using Microsoft.Playwright;
using Sanare.Core.Browser;
using Sanare.Core.Tests.Integration.Browser;
using Sanare.Core.Throttling;

namespace Sanare.Core.Tests.Integration.Throttling;

/// <summary>
/// Proves that the launched CDP backends (CloakBrowser and Scrapling) attach the throttle to their own browser, by
/// pacing navigations through the session's own limiter instead of Playwright's stand-in Chromium.
/// </summary>
[Collection(CloakBrowserCollection.Name)]
public class BackendThrottleTests
{
    private static readonly TimeSpan Tolerance = TimeSpan.FromMilliseconds(150);

    private static readonly RateLimitOptions Fast = new()
    {
        MinDelay = TimeSpan.FromSeconds(1),
        Jitter = TimeSpan.FromMilliseconds(200),
        BackoffBase = TimeSpan.FromSeconds(4),
        MaxBackoff = TimeSpan.FromSeconds(30),
        MaxRetries = 3,
        MaxHold = TimeSpan.FromSeconds(10),
    };

    public static TheoryData<BrowserBackend> CdpBackends => [BrowserBackend.CloakBrowser, BrowserBackend.Scrapling];

    [Theory]
    [MemberData(nameof(CdpBackends))]
    public async Task Playwright_ConsecutivePagesOnOneHostArePacedByTheSessionThrottle(BrowserBackend backend)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = ScriptedSite.Start();
        var limiter = new HostRateLimiter(Fast);
        await using var session = await LaunchOrSkipAsync(backend, limiter, ct);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.ConnectOverCDPAsync(session.Endpoint.ToString());
        var page = await browser.NewPageAsync();

        foreach (var name in new[] { "a", "b", "c" })
        {
            await page.GotoAsync(site.Page(name).ToString());
        }

        Assert.Equal(["/a", "/b", "/c"], site.Hits.Select(hit => hit.Path));
        Assert.All(site.Gaps(), gap => Assert.InRange(gap, Fast.MinDelay - Tolerance, TimeSpan.MaxValue));
        Assert.Same(limiter, ThrottleOf(session).Limiter);
    }

    [Theory]
    [MemberData(nameof(CdpBackends))]
    public async Task AgentBrowser_IsHeldUntilABackoffCausedByPlaywrightEnds(BrowserBackend backend)
    {
        var ct = TestContext.Current.CancellationToken;
        var agentBrowser = await BrowserAvailability.AgentBrowserOrSkipAsync(ct);
        await using var site = ScriptedSite.Start();
        site.Then(503);
        await using var session = await LaunchOrSkipAsync(backend, new HostRateLimiter(Fast), ct);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.ConnectOverCDPAsync(session.Endpoint.ToString());
        var page = await browser.NewPageAsync();
        var agentSession = $"sanare-test-{Guid.NewGuid():N}";
        string[] Args(params string[] command) => ["--session", agentSession, "--cdp", session.Endpoint.ToString(), .. command];

        var failed = await page.GotoAsync(site.Page("playwright").ToString());
        (int ExitCode, string Output)? open;
        try
        {
            open = await BrowserTools.RunAsync(agentBrowser, Args("open", site.Page("agent").ToString()), ct);
        }
        finally
        {
            await BrowserTools.RunAsync(agentBrowser, ["--session", agentSession, "close"], CancellationToken.None);
        }

        Assert.Equal(503, failed!.Status);
        Assert.NotNull(open);
        Assert.True(open.Value.ExitCode == 0, open.Value.Output);
        Assert.Equal(["/playwright", "/agent"], site.Hits.Select(hit => hit.Path));
        Assert.InRange(site.Gaps().Single(), Fast.BackoffBase - Tolerance, TimeSpan.MaxValue);
    }

    private static async Task<IBrowserSession> LaunchOrSkipAsync(BrowserBackend backend, HostRateLimiter limiter, CancellationToken ct)
    {
        await BrowserAvailability.SkipUnlessAvailableAsync(backend, ct);
        return backend == BrowserBackend.CloakBrowser
            ? await BrowserAvailability.LaunchCloakBrowserOrSkipAsync(ct, limiter)
            : await ScraplingBrowserSession.LaunchAsync(rateLimiter: limiter, cancellationToken: ct);
    }

    private static BrowserThrottle ThrottleOf(IBrowserSession session) => (session switch
    {
        CloakBrowserSession cloak => cloak.Throttle,
        ScraplingBrowserSession scrapling => scrapling.Throttle,
        _ => null,
    }) ?? throw new InvalidOperationException($"{session.GetType().Name} has no throttle attached.");
}
