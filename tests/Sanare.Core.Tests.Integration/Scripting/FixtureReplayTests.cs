using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Throttling;

namespace Sanare.Core.Tests.Integration.Scripting;

/// <summary>Replays recorded pages offline in a real Chromium and proves that nothing reaches a loopback server.</summary>
[Collection(CloakBrowserCollection.Name)]
public class FixtureReplayTests
{
    private const string Html = """
        <!doctype html><html><head><title>Recorded</title></head>
        <body><h1 id="name">Widget</h1><a id="more" href="/more">more</a></body></html>
        """;

    private static readonly JsonElement AnySchema = SchemaJson.Parse("""{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""");

    private const string ReadNameScript = """
        await Page.GotoAsync(Url);
        return JsonSerializer.Serialize(new { name = await Page.Locator("#name").InnerTextAsync(), url = Page.Url });
        """;

    private static HostRateLimiter? LimiterOf(IBrowserSession browser) => browser switch
    {
        CloakBrowserSession { Throttle: { } throttle } => throttle.Limiter,
        ScraplingBrowserSession { Throttle: { } throttle } => throttle.Limiter,
        _ => null,
    };

    private static string Describe(HostStatistics statistics) =>
        $"requests={statistics.Requests} throttle={string.Join(",", statistics.ThrottleResponses.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}x{pair.Value}"))} challenges={statistics.Challenges} pauses={statistics.Pauses} retries={statistics.Retries} escalations={statistics.Escalations} blocks={statistics.Blocks}";

    private static void AssertServed(FixtureRun run, Uri url)
    {
        Assert.Equal("Widget", run.Data.GetProperty("name").GetString());
        Assert.Equal(url.AbsoluteUri, run.Data.GetProperty("url").GetString());
        Assert.Equal(0, run.AbortedRequests);
    }

    private static void AssertBlocked(ScriptBrokenException broken)
    {
        Assert.Equal(ScriptFailure.FixtureNetworkBlocked, broken.Failure);
        Assert.StartsWith("blocked: no network in fixture mode", broken.Message, StringComparison.Ordinal);
        Assert.True(broken.AbortedRequests > 0);
    }

    private static void AssertFailedWithoutAborts(ScriptBrokenException broken, ScriptFailure failure)
    {
        Assert.Equal(failure, broken.Failure);
        Assert.Equal(0, broken.AbortedRequests);
    }

    [Fact]
    public async Task RunOnFixtureAsync_OnAThrottledSessionServesTheFixtureWithoutPacingRecordingOrReachingTheServer()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        await using var site = StaticPageServer.Start("<html><body>live</body></html>");
        await using var browser = await TestBrowser.LaunchAsync(ct);
        var limiter = LimiterOf(browser) ?? throw new InvalidOperationException("The test browser carries no throttle.");
        await using var runner = new PlaywrightScriptRunner(browser);
        var before = limiter.GetStatistics(site.Url);
        var requestsBefore = site.RequestCount;

        var stopwatch = Stopwatch.StartNew();
        var first = await runner.RunOnFixtureAsync(ReadNameScript, new FixtureReplay(site.Url, Html), AnySchema, cancellationToken: ct);
        var second = await runner.RunOnFixtureAsync(ReadNameScript, new FixtureReplay(site.Url, Html), AnySchema, cancellationToken: ct);
        stopwatch.Stop();

        TestContext.Current.TestOutputHelper?.WriteLine($"isolation: elapsed {stopwatch.ElapsedMilliseconds} ms for two replays, limiter {Describe(before)} -> {Describe(limiter.GetStatistics(site.Url))}, server requests {site.RequestCount - requestsBefore}");
        AssertServed(first, site.Url);
        AssertServed(second, site.Url);
        Assert.Equal(requestsBefore, site.RequestCount);
        Assert.Equal(Describe(before), Describe(limiter.GetStatistics(site.Url)));
    }

    [Fact]
    public async Task RunOnFixtureAsync_OnAThrottledSessionWhoseHostIsPausedStillServesTheFixtureInsteadOfALocal429()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        await using var site = StaticPageServer.Start("<html><body>live</body></html>");
        await using var browser = await TestBrowser.LaunchAsync(ct);
        var limiter = LimiterOf(browser) ?? throw new InvalidOperationException("The test browser carries no throttle.");
        await using var runner = new PlaywrightScriptRunner(browser);
        limiter.RecordResponse(site.Url, 429, "600");
        var before = limiter.GetStatistics(site.Url);

        var run = await runner.RunOnFixtureAsync(ReadNameScript, new FixtureReplay(site.Url, Html), AnySchema, cancellationToken: ct);

        Assert.Equal("Widget", run.Data.GetProperty("name").GetString());
        Assert.Equal(0, site.RequestCount);
        Assert.Equal(Describe(before), Describe(limiter.GetStatistics(site.Url)));
    }

    [Fact]
    public async Task RunOnFixtureAsync_ResolvesRelativeLinksAgainstTheFixtureUrlAndCountsNoAbortsForASelfContainedPage()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        await using var site = StaticPageServer.Start("live");
        await using var browser = await TestBrowser.LaunchAsync(ct);
        await using var runner = new PlaywrightScriptRunner(browser);
        var fixture = new FixtureReplay(new Uri(site.Url, "/shop/item?id=3#top"), Html);

        var run = await runner.RunOnFixtureAsync("""
            await Page.GotoAsync(Url);
            var href = await Page.Locator("#more").EvaluateAsync<string>("a => a.href");
            return JsonSerializer.Serialize(new { name = href });
            """, fixture, AnySchema, cancellationToken: ct);

        Assert.Equal(new Uri(site.Url, "/more").AbsoluteUri, run.Data.GetProperty("name").GetString());
        Assert.Equal(0, run.AbortedRequests);
        Assert.Equal(0, site.RequestCount);
    }

    [Fact]
    public async Task RunOnFixtureAsync_AnswersAListedSameOriginResponseAndAbortsAnUnlistedSubresource()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        await using var site = StaticPageServer.Start("live");
        await using var browser = await TestBrowser.LaunchAsync(ct);
        await using var runner = new PlaywrightScriptRunner(browser);
        var html = """<!doctype html><html><body><h1 id="name">Widget</h1><img src="/x.png"></body></html>""";
        var fixture = new FixtureReplay(
            site.Url,
            html,
            [new FixtureResponse(new Uri(site.Url, "/api/price?id=1"), "application/json", Encoding.UTF8.GetBytes("""{"price":"9.50"}"""))]);

        var run = await runner.RunOnFixtureAsync("""
            await Page.GotoAsync(Url);
            var price = await Page.EvaluateAsync<string>("fetch('/api/price?id=1').then(r => r.json()).then(j => j.price)");
            var status = await Page.EvaluateAsync<int>("fetch('/api/price?id=2').then(r => r.status).catch(() => -1)");
            return JsonSerializer.Serialize(new { name = price + "/" + status });
            """, fixture, AnySchema, cancellationToken: ct);

        Assert.Equal("9.50/-1", run.Data.GetProperty("name").GetString());
        Assert.True(run.AbortedRequests >= 2, $"expected the image and the unlisted fetch to be aborted, got {run.AbortedRequests}");
        Assert.Equal(0, site.RequestCount);
    }

    [Theory]
    [InlineData("await Page.GotoAsync(new Uri(new Uri(Url), \"/other\").AbsoluteUri); return \"{}\";")]
    [InlineData("try { await Page.GotoAsync(new Uri(new Uri(Url), \"/other\").AbsoluteUri); } catch (PlaywrightException) { } return \"{\\\"name\\\":\\\"caught\\\"}\";")]
    [InlineData("await Page.GotoAsync(Url); await Page.Locator(\"#more\").ClickAsync(); return \"{\\\"name\\\":\\\"clicked\\\"}\";")]
    [InlineData("await Page.GotoAsync(Url); try { await Page.EvaluateAsync(\"location.href = '/other'\"); await Task.Delay(500); } catch (PlaywrightException) { } return \"{\\\"name\\\":\\\"set\\\"}\";")]
    public async Task RunOnFixtureAsync_FailsAsFixtureNetworkBlockedWhenTheDraftNavigatesElsewhereEvenWhenItCatchesTheError(string script)
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        await using var site = StaticPageServer.Start("live");
        await using var browser = await TestBrowser.LaunchAsync(ct);
        var limiter = LimiterOf(browser)!;
        await using var runner = new PlaywrightScriptRunner(browser);
        var before = Describe(limiter.GetStatistics(site.Url));

        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(
            () => runner.RunOnFixtureAsync(script, new FixtureReplay(site.Url, Html), AnySchema, cancellationToken: ct));

        AssertBlocked(broken);
        Assert.Equal(0, site.RequestCount);
        Assert.Equal(before, Describe(limiter.GetStatistics(site.Url)));
    }

    [Theory]
    [InlineData("GetJsonAsync")]
    [InlineData("GetPdfTextAsync")]
    public async Task RunOnFixtureAsync_RefusesHttpCallsBeforeTheyAreMadeEvenWhenTheScriptCatchesTheError(string method)
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        await using var site = StaticPageServer.Start("live");
        await using var browser = await TestBrowser.LaunchAsync(ct);
        await using var runner = new PlaywrightScriptRunner(browser);
        var script = $$"""
            await Page.GotoAsync(Url);
            try { await Http.{{method}}(new Uri(new Uri(Url), "/api").AbsoluteUri); } catch (InvalidOperationException) { }
            return "{\"name\":\"caught\"}";
            """;

        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(
            () => runner.RunOnFixtureAsync(script, new FixtureReplay(site.Url, Html), AnySchema, cancellationToken: ct));

        Assert.Equal(ScriptFailure.FixtureNetworkBlocked, broken.Failure);
        Assert.Equal(0, site.RequestCount);
    }

    [Fact]
    public async Task RunOnFixtureAsync_BlocksAPageWebSocketSoItNeverOpensOrReachesTheServer()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        await using var site = StaticPageServer.Start("live");
        await using var browser = await TestBrowser.LaunchAsync(ct);
        await using var runner = new PlaywrightScriptRunner(browser);

        var run = await runner.RunOnFixtureAsync("""
            await Page.GotoAsync(Url);
            var state = await Page.EvaluateAsync<string>("new Promise(resolve => { try { const s = new WebSocket('ws://' + location.host + '/socket'); s.onopen = () => resolve('open'); s.onclose = () => resolve('closed'); s.onerror = () => resolve('error'); } catch (e) { resolve('threw: ' + e.message); } setTimeout(() => resolve('timeout'), 5000); })");
            return JsonSerializer.Serialize(new { name = state });
            """, new FixtureReplay(site.Url, Html), AnySchema, cancellationToken: ct);

        TestContext.Current.TestOutputHelper?.WriteLine($"websocket state {run.Data.GetProperty("name").GetString()}, aborted {run.AbortedRequests}, server requests {site.RequestCount}");
        Assert.NotEqual("open", run.Data.GetProperty("name").GetString());
        Assert.NotEqual("timeout", run.Data.GetProperty("name").GetString());
        Assert.Equal(0, site.RequestCount);
    }

    [Fact]
    public async Task RunOnFixtureAsync_RefusesAScriptThatRoutesPagesItselfBeforeTheBrowserIsTouched()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        await using var site = StaticPageServer.Start("live");
        await using var browser = await TestBrowser.LaunchAsync(ct);
        await using var runner = new PlaywrightScriptRunner(browser);

        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(() => runner.RunOnFixtureAsync("""
            await Page.RouteAsync("**/*", route => route.ContinueAsync());
            await Page.GotoAsync(new Uri(new Uri(Url), "/other").AbsoluteUri);
            return "{}";
            """, new FixtureReplay(site.Url, Html), AnySchema, cancellationToken: ct));

        Assert.Equal(ScriptFailure.Compilation, broken.Failure);
        Assert.Equal(0, site.RequestCount);
    }

    [Fact]
    public async Task RunOnFixtureAsync_KeepsTheCategoryOfOrdinaryFailuresAndReportsTheCount()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        await using var site = StaticPageServer.Start("live");
        await using var browser = await TestBrowser.LaunchAsync(ct);
        await using var runner = new PlaywrightScriptRunner(browser);
        var fixture = new FixtureReplay(site.Url, Html);

        var runtime = await Assert.ThrowsAsync<ScriptBrokenException>(() => runner.RunOnFixtureAsync(
            """await Page.GotoAsync(Url); await Page.Locator("#missing").ClickAsync(new LocatorClickOptions { Timeout = 500 }); return "{}";""", fixture, AnySchema, cancellationToken: ct));
        var noData = await Assert.ThrowsAsync<ScriptBrokenException>(() => runner.RunOnFixtureAsync(
            """await Page.GotoAsync(Url); return JsonSerializer.Serialize(new { name = (string?)null });""", fixture, AnySchema, cancellationToken: ct));
        await Assert.ThrowsAsync<OperationCanceledException>(() => runner.RunOnFixtureAsync(
            ReadNameScript, fixture, AnySchema, cancellationToken: new CancellationToken(true)));

        AssertFailedWithoutAborts(runtime, ScriptFailure.Runtime);
        AssertFailedWithoutAborts(noData, ScriptFailure.InvalidOutput);
        Assert.Equal(0, site.RequestCount);
    }

    [Fact]
    public async Task RunOnFixtureAsync_HonoursInputs()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        await using var site = StaticPageServer.Start("live");
        await using var browser = await TestBrowser.LaunchAsync(ct);
        await using var runner = new PlaywrightScriptRunner(browser);

        var run = await runner.RunOnFixtureAsync(
            """return JsonSerializer.Serialize(new { name = Inputs.GetProperty("size").GetString() });""",
            new FixtureReplay(site.Url, Html),
            AnySchema,
            ScriptInputs.From(new { size = "L" }),
            cancellationToken: ct);

        Assert.Equal("L", run.Data.GetProperty("name").GetString());
    }
    [Fact]
    public async Task RunOnFixtureAsync_NeverReachesTheServerThroughAWorkersWebSocketOrFetch()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        await using var site = StaticPageServer.Start("live");
        await using var browser = await TestBrowser.LaunchAsync(ct);
        await using var runner = new PlaywrightScriptRunner(browser);

        var script = """
            await Page.GotoAsync(Url);
            var state = await Page.EvaluateAsync<string>(@"new Promise(resolve => {
                const code = `const HOST = ${JSON.stringify(location.host)};
                    const ws = new WebSocket('ws://' + HOST + '/socket');
                    ws.onopen = () => postMessage('ws open');
                    ws.onerror = () => postMessage('ws error');
                    fetch('http://' + HOST + '/worker-fetch').then(() => postMessage('fetch ok'), () => postMessage('fetch failed'));
                `;
                const worker = new Worker(URL.createObjectURL(new Blob([code], { type: 'text/javascript' })));
                const seen = [];
                worker.onmessage = e => seen.push(e.data);
                worker.onerror = e => seen.push('worker error');
                setTimeout(() => resolve(seen.join(',')), 2500);
            })");
            return JsonSerializer.Serialize(new { name = "probe", seen = state });
            """;
        var schema = AnySchema;
        var live = await runner.RunAsync(script, site.Url, schema, cancellationToken: ct);
        var liveRequests = site.RequestCount;
        TestContext.Current.TestOutputHelper?.WriteLine($"control: live outcome '{live.GetProperty("seen").GetString()}' made {string.Join(' ', site.Requests)}");
        Assert.Contains("/worker-fetch", site.Requests);

        var run = await runner.RunOnFixtureAsync(script, new FixtureReplay(site.Url, Html), schema, cancellationToken: ct);

        TestContext.Current.TestOutputHelper?.WriteLine($"worker outcome '{run.Data.GetProperty("seen").GetString()}', aborted {run.AbortedRequests}, server requests {site.RequestCount - liveRequests}");
        Assert.Equal(liveRequests, site.RequestCount);
    }
}
