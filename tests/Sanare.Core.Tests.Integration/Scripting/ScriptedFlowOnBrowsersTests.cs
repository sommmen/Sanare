using Sanare.Core.Agents;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Tests.Integration.Browser;
using Sanare.Core.Tests.Integration.Throttling;
using Sanare.Core.Tests.Support;
using Sanare.Core.Throttling;

namespace Sanare.Core.Tests.Integration.Scripting;

/// <summary>
/// The write, reuse and repair flow with a scripted model on Scrapling's Chromium and on an external Chromium endpoint,
/// the two backends the live tests never reach on a machine with a CloakBrowser key. Scrapling skips when it cannot be installed.
/// </summary>
[Collection(ChromiumCollection.Name)]
public sealed class ScriptedFlowOnBrowsersTests : IDisposable
{
    private static readonly RateLimitOptions Unthrottled = new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero };

    private readonly string _scripts = Path.Combine(Path.GetTempPath(), $"sanare-backend-scripts-{Guid.NewGuid():N}");

    [Theory]
    [InlineData(BrowserBackend.Scrapling)]
    [InlineData(BrowserBackend.External)]
    public async Task ExtractAsync_AuthorsReusesAndRepairsAScriptOnTheBackend(BrowserBackend backend)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await LaunchAsync(backend, ct);
        var first = ProductFixture.Random() with { OnSale = true };
        await using var site = StaticPageServer.Start(first.Html);
        var store = new ScriptStore(_scripts);
        var schema = SchemaJson.Create<Product>();

        var authoring = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ProductScripts.SubmitTool, ProductScripts.Original),
            ScriptedChatClient.Says("Submitted."));
        var authored = await Extractor(authoring, browser, store).ExtractAsync<Product>(site.Url, ct);

        Assert.Equal(ExtractionSource.Authored, authored.Source);
        Assert.Equal(first.Name, authored.Data.Name);
        Assert.Equal(first.Price, authored.Data.Price);
        Assert.Single(store.History(site.Url, schema));

        var second = ProductFixture.Random() with { OnSale = false };
        site.Html = second.Html;
        var unused = new ScriptedChatClient();
        var reused = await Extractor(unused, browser, store).ExtractAsync<Product>(site.Url, ct);

        Assert.Equal(ExtractionSource.StoredScript, reused.Source);
        Assert.Equal(second.Sku, reused.Data.Sku);
        Assert.Equal(second.Stock, reused.Data.Stock);
        Assert.Empty(unused.Calls);

        site.Html = second.RedesignedHtml;
        var repairing = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ProductScripts.SubmitTool, ProductScripts.Patched),
            ScriptedChatClient.Says("Patched."));
        var repaired = await Extractor(repairing, browser, store).ExtractAsync<Product>(site.Url, ct);

        Assert.Equal(ExtractionSource.Repaired, repaired.Source);
        Assert.Equal(second.Name, repaired.Data.Name);
        Assert.Equal(second.Price, repaired.Data.Price);
        Assert.Equal(2, store.History(site.Url, schema).Count);
    }

    [Theory]
    [InlineData(BrowserBackend.Scrapling)]
    [InlineData(BrowserBackend.External)]
    public async Task RunAsync_RunsAStoredScriptWithoutAModelAndReportsALayoutChangeAsBroken(BrowserBackend backend)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = await LaunchAsync(backend, ct);
        var fixture = ProductFixture.Random();
        await using var site = StaticPageServer.Start(fixture.Html);
        var store = new ScriptStore(_scripts);
        var schema = SchemaJson.Create<Product>();
        store.Save(site.Url, schema, ProductScripts.Original, ["$.name", "$.sku", "$.price", "$.stock"]);
        var model = new ScriptedChatClient();
        var extractor = Extractor(model, browser, store);
        extractor.RepairBrokenScripts = false;

        var stored = await extractor.ExtractAsync<Product>(site.Url, ct);

        Assert.Equal(ExtractionSource.StoredScript, stored.Source);
        Assert.Equal(fixture.Name, stored.Data.Name);
        Assert.Equal(fixture.Stock, stored.Data.Stock);

        site.Html = fixture.RedesignedHtml;
        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(() => extractor.ExtractAsync<Product>(site.Url, ct));

        Assert.Equal(ScriptFailure.NoData, broken.Failure);
        Assert.Empty(model.Calls);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scripts))
        {
            // Git marks object files read-only, which Directory.Delete refuses on Windows.
            foreach (var file in Directory.EnumerateFiles(_scripts, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_scripts, recursive: true);
        }
    }

    private static async Task<BackendBrowser> LaunchAsync(BrowserBackend backend, CancellationToken cancellationToken)
    {
        if (backend == BrowserBackend.Scrapling)
        {
            await BrowserAvailability.SkipUnlessAvailableAsync(BrowserBackend.Scrapling, cancellationToken);
            var scrapling = await ScraplingBrowserSession.LaunchAsync(rateLimiter: new HostRateLimiter(Unthrottled), cancellationToken: cancellationToken);
            return new BackendBrowser(scrapling, scrapling);
        }

        var chromium = await ThrottledChromium.LaunchAsync(Unthrottled);
        return new BackendBrowser(new ExternalBrowserSession(chromium.CdpEndpoint), chromium);
    }

    private static ScriptedExtractor Extractor(ScriptedChatClient model, BackendBrowser browser, ScriptStore store)
    {
        var runner = new PlaywrightScriptRunner(browser.Session);
        return new ScriptedExtractor(new ExtractionScriptAuthor(new ChatClientAgentFactory(model), browser.Session, runner), runner, store);
    }

    private sealed class BackendBrowser(IBrowserSession session, IAsyncDisposable owner) : IAsyncDisposable
    {
        public IBrowserSession Session { get; } = session;

        public ValueTask DisposeAsync() => owner.DisposeAsync();
    }
}
