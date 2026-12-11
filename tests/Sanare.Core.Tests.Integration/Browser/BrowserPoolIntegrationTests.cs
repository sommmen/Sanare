using System.Diagnostics;
using System.Text.Json;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Tests.Integration.Throttling;

namespace Sanare.Core.Tests.Integration.Browser;

[Collection(ChromiumCollection.Name)]
public class BrowserPoolIntegrationTests(ITestOutputHelper output)
{
    private const string SetCookieScript = """
        await Page.GotoAsync(Url);
        await Page.EvaluateAsync("document.cookie = 'sanare=1; max-age=3600'");
        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["title"] = await Page.TitleAsync(), ["cookie"] = await Page.EvaluateAsync<string>("document.cookie") });
        """;

    private const string ReadCookieScript = """
        await Page.GotoAsync(Url);
        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["title"] = await Page.TitleAsync(), ["cookie"] = await Page.EvaluateAsync<string>("document.cookie") });
        """;

    // Every run launches its own Firefox, which is slow when the machine is busy.
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    private static readonly JsonElement Schema =
        SchemaJson.Parse("""{ "type": "object", "properties": { "title": { "type": "string" }, "cookie": { "type": "string" } } }""");

    [Fact]
    public async Task LeaseAsync_ReusesTheCamoufoxSessionAndKeepsRunsIsolated()
    {
        var ct = TestContext.Current.CancellationToken;
        await CamoufoxBrowserSessionTests.SkipUnlessInstalledAsync(ct);
        await using var site = StaticPageServer.StartWithTitle("pool");
        await using var pool = new BrowserPool(new BrowserPoolOptions { Order = [BrowserBackend.Camoufox] });

        var (firstLease, firstCookie, first) = await RunAsync(pool, SetCookieScript, site.Url, ct);
        var (secondLease, secondCookie, second) = await RunAsync(pool, ReadCookieScript, site.Url, ct);

        output.WriteLine($"first run (launch + run): {first.TotalSeconds:0.00}s; second run (reused session): {second.TotalSeconds:0.00}s; second reused: {secondLease.reused}");
        Assert.False(firstLease.reused);
        Assert.True(secondLease.reused);
        Assert.Same(firstLease.session, secondLease.session);
        Assert.Contains("sanare=1", firstCookie, StringComparison.Ordinal);
        Assert.DoesNotContain("sanare", secondCookie, StringComparison.Ordinal);
        Assert.True(second < first, $"The second run took {second}, the first {first}.");
    }

    private static async Task<((bool reused, IBrowserSession session), string cookie, TimeSpan elapsed)> RunAsync(BrowserPool pool, string script, Uri url, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        await using var lease = await pool.LeaseAsync(BrowserBackend.Camoufox, cancellationToken);
        var runner = new PlaywrightScriptRunner(lease.Session, rateLimiter: pool.RateLimiter);
        var data = await runner.RunAsync(script, url, Schema, Timeout, cancellationToken);
        watch.Stop();
        return ((lease.Reused, lease.Session), data.GetProperty("cookie").GetString()!, watch.Elapsed);
    }
}
