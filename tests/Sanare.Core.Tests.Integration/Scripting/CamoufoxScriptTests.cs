using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Tests.Integration.Browser;
using Sanare.Core.Tests.Integration.Throttling;
using Sanare.Core.Throttling;

namespace Sanare.Core.Tests.Integration.Scripting;

/// <summary>Runs scripts on Camoufox, which Playwright cannot attach to, so the script host launches its own Firefox.</summary>
[Collection(ChromiumCollection.Name)]
public class CamoufoxScriptTests
{
    private const string Script = """
        await Page.GotoAsync(Url);
        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["title"] = await Page.TitleAsync() });
        """;

    // Every run launches its own Firefox, which is slow when the machine is busy.
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    private static readonly System.Text.Json.JsonElement Schema =
        SchemaJson.Parse("""{ "type": "object", "properties": { "title": { "type": ["string", "null"] } } }""");

    [Fact]
    public async Task RunAsync_ReadsThePageInCamoufox()
    {
        var ct = TestContext.Current.CancellationToken;
        await CamoufoxBrowserSessionTests.SkipUnlessInstalledAsync(ct);
        var title = $"Sanare {Guid.NewGuid():N}";
        await using var site = StaticPageServer.StartWithTitle(title);
        await using var browser = await CamoufoxBrowserSession.LaunchAsync(cancellationToken: ct);
        await using var runner = new PlaywrightScriptRunner(browser);

        var data = await runner.RunAsync(
            "await Page.GotoAsync(Url); return JsonSerializer.Serialize(new Dictionary<string, object?> { [\"agent\"] = await Page.EvaluateAsync<string>(\"navigator.userAgent\"), [\"title\"] = await Page.TitleAsync() });",
            site.Url,
            SchemaJson.Parse("""{ "type": "object", "properties": { "agent": { "type": "string" }, "title": { "type": "string" } } }"""),
            timeout: Timeout,
            cancellationToken: ct);

        Assert.Contains("Firefox", data.GetProperty("agent").GetString(), StringComparison.Ordinal);
        Assert.Equal(title, data.GetProperty("title").GetString());
    }

    [Fact]
    public async Task RunAsync_AnswersALocal429WithoutTouchingTheSiteWhileTheSessionsLimiterBacksOff()
    {
        var ct = TestContext.Current.CancellationToken;
        await CamoufoxBrowserSessionTests.SkipUnlessInstalledAsync(ct);
        var options = new RateLimitOptions { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero, MaxHold = TimeSpan.FromSeconds(2) };
        await using var site = ScriptedSite.Start();
        site.Then(429, retryAfter: "25");
        await using var browser = await CamoufoxBrowserSession.LaunchAsync(rateLimiter: new HostRateLimiter(options), cancellationToken: ct);
        await using var runner = new PlaywrightScriptRunner(browser);

        var first = await Assert.ThrowsAsync<ScriptBrokenException>(() => runner.RunAsync(Script, site.Page("first"), Schema, timeout: Timeout, cancellationToken: ct));
        var second = await Assert.ThrowsAsync<ScriptBrokenException>(() => runner.RunAsync(Script, site.Page("second"), Schema, timeout: Timeout, cancellationToken: ct));

        Assert.Equal(ScriptFailure.Throttled, first.Failure);
        Assert.Equal(ScriptFailure.Throttled, second.Failure);
        Assert.Equal(["/first"], site.Hits.Select(hit => hit.Path));
    }

    [Fact]
    public async Task RunAsync_ReportsAThrottledSiteInsteadOfBrokenOutput()
    {
        var ct = TestContext.Current.CancellationToken;
        await CamoufoxBrowserSessionTests.SkipUnlessInstalledAsync(ct);
        await using var site = ScriptedSite.Start();
        site.Then(503);
        await using var browser = await CamoufoxBrowserSession.LaunchAsync(cancellationToken: ct);
        await using var runner = new PlaywrightScriptRunner(browser);

        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(() => runner.RunAsync(Script, site.Page("down"), Schema, timeout: Timeout, cancellationToken: ct));

        Assert.Equal(ScriptFailure.Throttled, broken.Failure);
    }
}
