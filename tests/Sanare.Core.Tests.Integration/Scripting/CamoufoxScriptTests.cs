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
    public async Task RunAsync_PacesScriptNavigationsThroughTheSessionsRateLimiter()
    {
        var ct = TestContext.Current.CancellationToken;
        await CamoufoxBrowserSessionTests.SkipUnlessInstalledAsync(ct);
        var options = new RateLimitOptions { MinDelay = TimeSpan.FromSeconds(12), Jitter = TimeSpan.Zero };
        await using var site = ScriptedSite.Start();
        await using var browser = await CamoufoxBrowserSession.LaunchAsync(rateLimiter: new HostRateLimiter(options), cancellationToken: ct);
        await using var runner = new PlaywrightScriptRunner(browser);

        foreach (var name in new[] { "warmup", "first", "second" })
        {
            await runner.RunAsync(Script, site.Page(name), Schema, timeout: Timeout, cancellationToken: ct);
        }

        // The cold first navigation trails its admission, so the first gap is skipped; a Firefox launch is shorter than the delay.
        Assert.Equal(["/warmup", "/first", "/second"], site.Hits.Select(hit => hit.Path));
        Assert.All(site.Gaps().Skip(1), gap => Assert.InRange(gap, options.MinDelay - TimeSpan.FromSeconds(2), TimeSpan.MaxValue));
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
