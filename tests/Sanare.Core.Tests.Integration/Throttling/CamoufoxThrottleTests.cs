using Sanare.Core.Browser;
using Sanare.Core.Tests.Integration.Browser;
using Sanare.Core.Throttling;

namespace Sanare.Core.Tests.Integration.Throttling;

/// <summary>Proves the Firefox throttle: agent-browser drives Camoufox over WebDriver BiDi while a loopback site records arrivals.</summary>
[Collection(ChromiumCollection.Name)]
public class CamoufoxThrottleTests
{
    // Arrival at the site trails admission by Firefox's load time, which varies between runner and laptop.
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(1);

    private static readonly RateLimitOptions Fast = new()
    {
        MinDelay = TimeSpan.FromSeconds(3),
        Jitter = TimeSpan.Zero,
        BackoffBase = TimeSpan.FromSeconds(4),
        MaxBackoff = TimeSpan.FromSeconds(30),
        MaxRetries = 3,
        MaxHold = TimeSpan.FromSeconds(10),
    };

    [Fact]
    public async Task AgentBrowser_ConsecutivePagesOnOneHostArePaced()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = ScriptedSite.Start();
        await using var browser = await LaunchOrSkipAsync(Fast, ct);
        var agentBrowser = await BrowserAvailability.AgentBrowserOrSkipAsync(ct);
        var session = $"sanare-test-{Guid.NewGuid():N}";

        try
        {
            // The first navigation is slower than its admission on a cold browser, which shortens the first measured gap.
            foreach (var name in new[] { "warmup", "a", "b", "c" })
            {
                await BrowserTools.RunAsync(agentBrowser, ["--session", session, "--cdp", browser.Endpoint.ToString(), "open", site.Page(name).ToString()], ct);
            }
        }
        finally
        {
            await BrowserTools.RunAsync(agentBrowser, ["--session", session, "close"], CancellationToken.None);
        }

        Assert.Equal(["/warmup", "/a", "/b", "/c"], site.Hits.Select(hit => hit.Path));
        Assert.All(site.Gaps().Skip(1), gap => Assert.InRange(gap, Fast.MinDelay - Tolerance, TimeSpan.MaxValue));
    }

    [Fact]
    public async Task AgentBrowser_IsHeldUntilTheBackoffAfterAThrottleStatusEnds()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = ScriptedSite.Start();
        site.Then(503);
        await using var browser = await LaunchOrSkipAsync(Fast, ct);
        var agentBrowser = await BrowserAvailability.AgentBrowserOrSkipAsync(ct);
        var session = $"sanare-test-{Guid.NewGuid():N}";

        try
        {
            await BrowserTools.RunAsync(agentBrowser, ["--session", session, "--cdp", browser.Endpoint.ToString(), "open", site.Page("first").ToString()], ct);
            await BrowserTools.RunAsync(agentBrowser, ["--session", session, "--cdp", browser.Endpoint.ToString(), "open", site.Page("second").ToString()], ct);
        }
        finally
        {
            await BrowserTools.RunAsync(agentBrowser, ["--session", session, "close"], CancellationToken.None);
        }

        Assert.Equal(["/first", "/second"], site.Hits.Select(hit => hit.Path));
        Assert.InRange(site.Gaps().Single(), Fast.BackoffBase - Tolerance, TimeSpan.MaxValue);
    }

    [Fact]
    public async Task AgentBrowser_GetsALocal429WithoutTouchingTheSiteWhileTheHostIsBackingOffForLong()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = ScriptedSite.Start();
        site.Then(429, retryAfter: "25");
        await using var browser = await LaunchOrSkipAsync(Fast with { MaxHold = TimeSpan.FromSeconds(2) }, ct);
        var agentBrowser = await BrowserAvailability.AgentBrowserOrSkipAsync(ct);
        var session = $"sanare-test-{Guid.NewGuid():N}";

        (int ExitCode, string Output)? second;
        try
        {
            await BrowserTools.RunAsync(agentBrowser, ["--session", session, "--cdp", browser.Endpoint.ToString(), "open", site.Page("first").ToString()], ct);
            second = await BrowserTools.RunAsync(agentBrowser, ["--session", session, "--cdp", browser.Endpoint.ToString(), "open", site.Page("second").ToString()], ct);
            Assert.Contains("429 Rate limited", second!.Value.Output + await TitleAsync(agentBrowser, session, ct), StringComparison.Ordinal);
        }
        finally
        {
            await BrowserTools.RunAsync(agentBrowser, ["--session", session, "close"], CancellationToken.None);
        }

        Assert.Equal(["/first"], site.Hits.Select(hit => hit.Path));
    }

    private static async Task<string> TitleAsync(string agentBrowser, string session, CancellationToken ct) =>
        (await BrowserTools.RunAsync(agentBrowser, ["--session", session, "get", "title"], ct))?.Output ?? string.Empty;

    private static async Task<CamoufoxBrowserSession> LaunchOrSkipAsync(RateLimitOptions options, CancellationToken ct)
    {
        await CamoufoxBrowserSessionTests.SkipUnlessInstalledAsync(ct);
        return await CamoufoxBrowserSession.LaunchAsync(rateLimiter: new HostRateLimiter(options), cancellationToken: ct);
    }
}
