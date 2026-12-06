using System.Diagnostics;
using System.Text.Json;
using Microsoft.Playwright;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Throttling;

namespace Sanare.Core.Tests.Integration.Throttling;

/// <summary>
/// Proves the throttle on both browsing surfaces: Playwright in this process (hand-written code and the extraction script
/// runner), and agent-browser (the agent's browser tool) attached over CDP from another process. The site is a loopback server that records every request.
/// </summary>
[Collection(ChromiumCollection.Name)]
public class BrowserThrottleTests
{
    // Request timestamps are taken at the server, slightly after the throttle releases them.
    private static readonly TimeSpan Tolerance = TimeSpan.FromMilliseconds(150);

    private static readonly RateLimitOptions Fast = new()
    {
        MinDelay = TimeSpan.FromSeconds(1),
        Jitter = TimeSpan.FromMilliseconds(200),
        BackoffBase = TimeSpan.FromSeconds(1),
        MaxBackoff = TimeSpan.FromSeconds(30),
        MaxRetries = 3,
        MaxHold = TimeSpan.FromSeconds(10),
    };

    private const string TitleScript = """
        await Page.GotoAsync(Url);
        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["title"] = await Page.TitleAsync() });
        """;

    private static readonly JsonElement TitleSchema = SchemaJson.Parse("""
        { "type": "object", "properties": { "title": { "type": ["string", "null"] } } }
        """);

    [Fact]
    public async Task Playwright_ConsecutivePagesOnOneHostArePaced()
    {
        await using var site = ScriptedSite.Start();
        await using var chromium = await ThrottledChromium.LaunchAsync(Fast);
        var page = await chromium.Browser.NewPageAsync();

        foreach (var name in new[] { "a", "b", "c" })
        {
            await page.GotoAsync(site.Page(name).ToString());
        }

        Assert.Equal(["/a", "/b", "/c"], site.Hits.Select(hit => hit.Path));
        Assert.All(site.Gaps(), gap => Assert.InRange(gap, Fast.MinDelay - Tolerance, TimeSpan.MaxValue));
    }

    [Fact]
    public async Task Playwright_DifferentHostsAreNotPacedAgainstEachOther()
    {
        await using var first = ScriptedSite.Start();
        await using var second = ScriptedSite.Start();
        await using var chromium = await ThrottledChromium.LaunchAsync(Fast with { MinDelay = TimeSpan.FromSeconds(10) });
        var page = await chromium.Browser.NewPageAsync();

        var elapsed = Stopwatch.StartNew();
        await page.GotoAsync(first.Page("a").ToString());
        await page.GotoAsync(second.Page("a").ToString());

        Assert.InRange(elapsed.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Playwright_GotoAsyncRetriesThrottleStatusesWithExponentialBackoff()
    {
        await using var site = ScriptedSite.Start();
        site.Then(429).Then(503).Then(403);
        await using var chromium = await ThrottledChromium.LaunchAsync(Fast);
        var page = await chromium.Browser.NewPageAsync();

        var response = await chromium.Throttle.GotoAsync(page, site.Page("item"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(200, response!.Status);
        Assert.Equal(4, site.Hits.Count);
        var gaps = site.Gaps();
        Assert.InRange(gaps[0], TimeSpan.FromSeconds(1) - Tolerance, TimeSpan.FromSeconds(4));
        Assert.InRange(gaps[1], TimeSpan.FromSeconds(2) - Tolerance, TimeSpan.FromSeconds(5));
        Assert.InRange(gaps[2], TimeSpan.FromSeconds(4) - Tolerance, TimeSpan.FromSeconds(7));
    }

    [Fact]
    public async Task Playwright_GotoAsyncGivesUpAfterMaxRetries()
    {
        await using var site = ScriptedSite.Start();
        site.Then(500).Then(500).Then(500);
        await using var chromium = await ThrottledChromium.LaunchAsync(Fast with { MaxRetries = 2 });
        var page = await chromium.Browser.NewPageAsync();

        var response = await chromium.Throttle.GotoAsync(page, site.Page("down"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(500, response!.Status);
        Assert.Equal(3, site.Hits.Count);
    }

    [Fact]
    public async Task Playwright_RetryAfterIsHonoured()
    {
        await using var site = ScriptedSite.Start();
        site.Then(429, retryAfter: "3");
        await using var chromium = await ThrottledChromium.LaunchAsync(Fast);
        var page = await chromium.Browser.NewPageAsync();

        var response = await chromium.Throttle.GotoAsync(page, site.Page("item"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(200, response!.Status);
        Assert.InRange(site.Gaps().Single(), TimeSpan.FromSeconds(3) - Tolerance, TimeSpan.FromSeconds(6));
    }

    [Fact]
    public async Task Playwright_ANetworkErrorDoesNotClaimAnotherTurn()
    {
        var closed = ScriptedSite.Start();
        var url = closed.Page("gone");
        await closed.DisposeAsync();
        var options = Fast with { MinDelay = TimeSpan.FromSeconds(10), Jitter = TimeSpan.Zero };
        await using var chromium = await ThrottledChromium.LaunchAsync(options);
        var page = await chromium.Browser.NewPageAsync();

        var elapsed = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<PlaywrightException>(() => page.GotoAsync(url.ToString()));

        Assert.Contains("ERR_CONNECTION_REFUSED", error.Message, StringComparison.Ordinal);
        Assert.InRange(elapsed.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
        chromium.Throttle.Limiter.TryReserve(url, TimeSpan.MaxValue, out var wait);
        Assert.InRange(wait, TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Playwright_DisposingTheThrottleReleasesAHeldNavigation()
    {
        await using var site = ScriptedSite.Start();
        var options = Fast with { MinDelay = TimeSpan.FromSeconds(30), Jitter = TimeSpan.Zero };
        await using var chromium = await ThrottledChromium.LaunchAsync(options);
        var page = await chromium.Browser.NewPageAsync();
        await page.GotoAsync(site.Page("first").ToString());

        var held = page.GotoAsync(site.Page("second").ToString());
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.False(held.IsCompleted);
        await chromium.Throttle.DisposeAsync();

        var response = await held.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(200, response!.Status);
    }

    [Fact]
    public async Task ScriptRunner_ConsecutiveRunsOnOneHostArePaced()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = ScriptedSite.Start();
        await using var chromium = await ThrottledChromium.LaunchAsync(Fast);
        await using var runner = new PlaywrightScriptRunner(chromium.Session);

        foreach (var name in new[] { "a", "b", "c" })
        {
            await runner.RunAsync(TitleScript, site.Page(name), TitleSchema, cancellationToken: ct);
        }

        Assert.Equal(["/a", "/b", "/c"], site.Hits.Select(hit => hit.Path));
        Assert.All(site.Gaps(), gap => Assert.InRange(gap, Fast.MinDelay - Tolerance, TimeSpan.MaxValue));
    }

    [Fact]
    public async Task ScriptRunner_ReportsAThrottledPageAsThrottledNotAsABrokenScript()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = ScriptedSite.Start();
        site.Then(429, retryAfter: "2");
        await using var chromium = await ThrottledChromium.LaunchAsync(Fast);
        await using var runner = new PlaywrightScriptRunner(chromium.Session);

        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(
            () => runner.RunAsync(TitleScript, site.Page("item"), TitleSchema, cancellationToken: ct));
        var data = await runner.RunAsync(TitleScript, site.Page("item"), TitleSchema, cancellationToken: ct);

        Assert.Equal(ScriptFailure.Throttled, broken.Failure);
        Assert.Contains("429", broken.Message, StringComparison.Ordinal);
        Assert.Equal("200 /item", data.GetProperty("title").GetString());
        Assert.InRange(site.Gaps().Single(), TimeSpan.FromSeconds(2) - Tolerance, TimeSpan.MaxValue);
    }

    [Fact]
    public async Task ScriptRunner_ReportsAChallengePageServedWith200AsThrottledAndKeepsDoublingTheBackoff()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = StaticPageServer.Start("<!doctype html><html><head><title>Just a moment...</title></head><body>Please verify you are a human.</body></html>");
        await using var chromium = await ThrottledChromium.LaunchAsync(Fast with { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero, BackoffBase = TimeSpan.FromSeconds(2), MaxBackoff = TimeSpan.FromSeconds(30) });
        var limiter = chromium.Throttle.Limiter;
        await using var runner = new PlaywrightScriptRunner(chromium.Session, TextChallengeDetector.Default, chromium.Throttle.Limiter);

        var first = await Assert.ThrowsAsync<ScriptBrokenException>(() => runner.RunAsync(TitleScript, site.Url, TitleSchema, cancellationToken: ct));
        var firstCooldown = limiter.Cooldown(site.Url);
        var second = await Assert.ThrowsAsync<ScriptBrokenException>(() => runner.RunAsync(TitleScript, site.Url, TitleSchema, cancellationToken: ct));
        var secondCooldown = limiter.Cooldown(site.Url);

        Assert.Equal(ScriptFailure.Throttled, first.Failure);
        Assert.Equal(ScriptFailure.Throttled, second.Failure);
        Assert.InRange(firstCooldown, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(2));
        Assert.InRange(secondCooldown, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(4));
        var statistics = limiter.GetStatistics(site.Url);
        Assert.Equal(2, statistics.Challenges);
        Assert.Equal(2, statistics.Pauses);
        Assert.Equal(2, statistics.Requests);
        Assert.Empty(statistics.ThrottleResponses);
    }

    [Fact]
    public async Task ScriptRunner_CountsEveryPageLoadAndThrottleResponseOfAHost()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = ScriptedSite.Start();
        site.Then(503);
        await using var chromium = await ThrottledChromium.LaunchAsync(Fast with { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero, BackoffBase = TimeSpan.FromMilliseconds(100) });
        await using var runner = new PlaywrightScriptRunner(chromium.Session, TextChallengeDetector.Default, chromium.Throttle.Limiter);

        await Assert.ThrowsAsync<ScriptBrokenException>(() => runner.RunAsync(TitleScript, site.Page("a"), TitleSchema, cancellationToken: ct));
        await runner.RunAsync(TitleScript, site.Page("a"), TitleSchema, cancellationToken: ct);

        var statistics = chromium.Throttle.Limiter.GetStatistics(site.Url);
        Assert.Equal(2, statistics.Requests);
        Assert.Equal(1, statistics.ThrottleResponses[503]);
        Assert.Equal(0, statistics.Challenges);
        Assert.Equal(1, statistics.Pauses);
    }

    [Fact]
    public async Task AgentBrowser_ConsecutivePagesOnOneHostArePaced()
    {
        ThrottledChromium.SkipUnlessAgentBrowserInstalled();
        var ct = TestContext.Current.CancellationToken;
        var options = Fast with { MinDelay = TimeSpan.FromSeconds(3) };
        await using var site = ScriptedSite.Start();
        await using var chromium = await ThrottledChromium.LaunchAsync(options);
        var session = $"sanare-test-{Guid.NewGuid():N}";

        try
        {
            foreach (var name in new[] { "a", "b", "c" })
            {
                await chromium.AgentBrowserAsync(session, ct, "open", site.Page(name).ToString());
            }
        }
        finally
        {
            await chromium.AgentBrowserAsync(session, CancellationToken.None, "close");
        }

        Assert.Equal(["/a", "/b", "/c"], site.Hits.Select(hit => hit.Path));
        Assert.All(site.Gaps(), gap => Assert.InRange(gap, options.MinDelay - Tolerance, TimeSpan.MaxValue));
    }

    [Fact]
    public async Task AgentBrowser_IsHeldUntilABackoffCausedByPlaywrightEnds()
    {
        ThrottledChromium.SkipUnlessAgentBrowserInstalled();
        var ct = TestContext.Current.CancellationToken;
        var options = Fast with { BackoffBase = TimeSpan.FromSeconds(4) };
        await using var site = ScriptedSite.Start();
        site.Then(503);
        await using var chromium = await ThrottledChromium.LaunchAsync(options);
        var page = await chromium.Browser.NewPageAsync();
        var session = $"sanare-test-{Guid.NewGuid():N}";

        var failed = await page.GotoAsync(site.Page("playwright").ToString());
        try
        {
            var output = await chromium.AgentBrowserAsync(session, ct, "open", site.Page("agent").ToString());
            Assert.Contains("200 /agent", output, StringComparison.Ordinal);
        }
        finally
        {
            await chromium.AgentBrowserAsync(session, CancellationToken.None, "close");
        }

        Assert.Equal(503, failed!.Status);
        Assert.Equal(["/playwright", "/agent"], site.Hits.Select(hit => hit.Path));
        Assert.InRange(site.Gaps().Single(), options.BackoffBase - Tolerance, TimeSpan.MaxValue);
    }

    [Fact]
    public async Task AgentBrowser_GetsALocal429WithoutTouchingTheSiteWhileTheHostIsBackingOffForLong()
    {
        ThrottledChromium.SkipUnlessAgentBrowserInstalled();
        var ct = TestContext.Current.CancellationToken;
        var options = Fast with { MaxHold = TimeSpan.FromSeconds(2) };
        await using var site = ScriptedSite.Start();
        site.Then(429, retryAfter: "25");
        await using var chromium = await ThrottledChromium.LaunchAsync(options);
        var page = await chromium.Browser.NewPageAsync();
        var session = $"sanare-test-{Guid.NewGuid():N}";

        await page.GotoAsync(site.Page("playwright").ToString());
        string output;
        try
        {
            output = await chromium.AgentBrowserAsync(session, ct, "open", site.Page("agent").ToString());
        }
        finally
        {
            await chromium.AgentBrowserAsync(session, CancellationToken.None, "close");
        }

        Assert.Contains("429 Rate limited", output, StringComparison.Ordinal);
        Assert.Equal(["/playwright"], site.Hits.Select(hit => hit.Path));
    }

    [Fact]
    public async Task Playwright_IsHeldUntilABackoffCausedByAgentBrowserEnds()
    {
        ThrottledChromium.SkipUnlessAgentBrowserInstalled();
        var ct = TestContext.Current.CancellationToken;
        var options = Fast with { BackoffBase = TimeSpan.FromSeconds(4) };
        await using var site = ScriptedSite.Start();
        site.Then(429);
        await using var chromium = await ThrottledChromium.LaunchAsync(options);
        var session = $"sanare-test-{Guid.NewGuid():N}";

        try
        {
            await chromium.AgentBrowserAsync(session, ct, "open", site.Page("agent").ToString());
        }
        finally
        {
            await chromium.AgentBrowserAsync(session, CancellationToken.None, "close");
        }

        var page = await chromium.Browser.NewPageAsync();
        var response = await page.GotoAsync(site.Page("playwright").ToString());

        Assert.Equal(200, response!.Status);
        Assert.Equal(["/agent", "/playwright"], site.Hits.Select(hit => hit.Path));
        Assert.InRange(site.Gaps().Single(), options.BackoffBase - Tolerance, TimeSpan.MaxValue);
    }
}
