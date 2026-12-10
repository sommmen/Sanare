using System.Text.Json;
using Microsoft.Playwright;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Tests.Integration.Throttling;
using Sanare.Core.Throttling;

namespace Sanare.Core.Tests.Integration.Scripting;

/// <summary>
/// The script <c>Http</c> global against a loopback site, on Playwright's Chromium with a <see cref="BrowserThrottle"/>,
/// so it needs no gateway, model or real site.
/// </summary>
[Collection(ChromiumCollection.Name)]
public sealed class ScriptHttpTests
{
    private static readonly RateLimitOptions Fast = new() { MinDelay = TimeSpan.FromMilliseconds(600), Jitter = TimeSpan.Zero, BackoffBase = TimeSpan.FromSeconds(2), MaxBackoff = TimeSpan.FromSeconds(30) };

    private static readonly JsonElement Schema = SchemaJson.Parse("""
        {"type":"object","required":["cookie"],"properties":{"cookie":{"type":["string","null"]},"count":{"type":["integer","null"]}}}
        """);

    private const string CookieScript = """
        await Page.GotoAsync(Url);
        var response = await Http.GetJsonAsync(Url + "api");
        return JsonSerializer.Serialize(new { cookie = response.Body.GetProperty("cookie").GetString(), count = response.Body.GetProperty("items").GetArrayLength() });
        """;

    [Fact]
    public async Task PlaywrightRequestApi_BypassesTheBrowserThrottleThatPacesNavigations()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = JsonApiSite.Start();
        await using var chromium = await ThrottledChromium.LaunchAsync(Fast);
        var limiter = chromium.Throttle.Limiter;
        limiter.RecordResponse(site.Url, 429, "120");
        await using var context = await chromium.Browser.NewContextAsync();
        var page = await context.NewPageAsync();

        var navigation = await page.GotoAsync(site.Url.ToString());
        Assert.Equal(429, navigation?.Status);
        Assert.Empty(site.Hits);

        var response = await context.APIRequest.GetAsync(site.Api.ToString());

        Assert.Equal(200, response.Status);
        Assert.Equal(["/api"], site.Hits.Select(hit => hit.Path));
        Assert.Equal(0, limiter.GetStatistics(site.Url).Requests);
    }

    [Fact]
    public async Task Http_ReturnsTheParsedBodyAndSendsTheCookieThePageSet()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = JsonApiSite.Start();
        await using var chromium = await ThrottledChromium.LaunchAsync(Fast);
        await using var runner = new PlaywrightScriptRunner(chromium.Session, TextChallengeDetector.Default, chromium.Throttle.Limiter);

        var data = await runner.RunAsync(CookieScript, site.Url, Schema, cancellationToken: ct);

        Assert.Equal("session=abc123", data.GetProperty("cookie").GetString());
        Assert.Equal(3, data.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Http_IsPacedAndCountedByTheHostRateLimiterLikeAPageLoad()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = JsonApiSite.Start();
        await using var chromium = await ThrottledChromium.LaunchAsync(Fast);
        var limiter = chromium.Throttle.Limiter;
        await using var runner = new PlaywrightScriptRunner(chromium.Session, TextChallengeDetector.Default, limiter);

        await runner.RunAsync(CookieScript, site.Url, Schema, cancellationToken: ct);

        Assert.Equal(["/", "/api"], site.Hits.Select(hit => hit.Path));
        Assert.Equal(2, limiter.GetStatistics(site.Url).Requests);
        Assert.InRange(site.Hits[1].At - site.Hits[0].At, Fast.MinDelay - TimeSpan.FromMilliseconds(150), TimeSpan.MaxValue);
    }

    [Theory]
    [InlineData(429, "5")]
    [InlineData(503, null)]
    public async Task Http_ReportsAThrottleStatusAsThrottledAndPausesTheHostForEverySurface(int status, string? retryAfter)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = JsonApiSite.Start();
        site.ApiStatus = status;
        site.ApiRetryAfter = retryAfter;
        await using var chromium = await ThrottledChromium.LaunchAsync(Fast);
        var limiter = chromium.Throttle.Limiter;
        await using var runner = new PlaywrightScriptRunner(chromium.Session, TextChallengeDetector.Default, limiter);

        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(() => runner.RunAsync(CookieScript, site.Url, Schema, cancellationToken: ct));

        Assert.Equal(ScriptFailure.Throttled, broken.Failure);
        Assert.Contains(status.ToString(System.Globalization.CultureInfo.InvariantCulture), broken.Message, StringComparison.Ordinal);
        Assert.True(limiter.Cooldown(site.Url) > TimeSpan.Zero);
        Assert.Equal(1, limiter.GetStatistics(site.Url).ThrottleResponses[status]);
    }

    [Fact]
    public async Task Http_ReportsAChallengeBodyServedWithA200AsThrottled()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = JsonApiSite.Start();
        site.ApiBody = "Just a moment... Please verify you are a human.";
        await using var chromium = await ThrottledChromium.LaunchAsync(Fast);
        var limiter = chromium.Throttle.Limiter;
        await using var runner = new PlaywrightScriptRunner(chromium.Session, TextChallengeDetector.Default, limiter);

        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(() => runner.RunAsync(CookieScript, site.Url, Schema, cancellationToken: ct));

        Assert.Equal(ScriptFailure.Throttled, broken.Failure);
        Assert.Equal(1, limiter.GetStatistics(site.Url).Challenges);
        Assert.True(limiter.Cooldown(site.Url) > TimeSpan.Zero);
    }

    [Fact]
    public async Task Http_EndsTheRunAsThrottledEvenWhenTheScriptSwallowsTheError()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = JsonApiSite.Start();
        site.ApiStatus = 429;
        await using var chromium = await ThrottledChromium.LaunchAsync(Fast);
        await using var runner = new PlaywrightScriptRunner(chromium.Session, TextChallengeDetector.Default, chromium.Throttle.Limiter);

        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(() => runner.RunAsync("""
            await Page.GotoAsync(Url);
            try { await Http.GetJsonAsync(Url + "api"); } catch (Exception) { }
            return JsonSerializer.Serialize(new { cookie = "x" });
            """, site.Url, Schema, cancellationToken: ct));

        Assert.Equal(ScriptFailure.Throttled, broken.Failure);
    }
}
