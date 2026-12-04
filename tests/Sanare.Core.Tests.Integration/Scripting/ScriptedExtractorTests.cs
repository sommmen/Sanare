using Sanare.Core.Agents;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;

namespace Sanare.Core.Tests.Integration.Scripting;

/// <summary>The full flow: an agent writes a script once, later runs use only the script, and a broken script is repaired.</summary>
[Collection(CloakBrowserCollection.Name)]
public sealed class ScriptedExtractorTests : IDisposable
{
    private readonly string _scripts = Path.Combine(Path.GetTempPath(), $"sanare-scripts-{Guid.NewGuid():N}");

    [Fact]
    public async Task ExtractAsync_AuthorsOnceThenRunsTheScriptWithoutAModelAndRepairsItWhenThePageChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        await LocalOmniRoute.SkipUnlessReachableAsync(ct);

        var first = ProductFixture.Random() with { OnSale = true };
        await using var site = StaticPageServer.Start(first.Html);
        await using var browser = await TestBrowser.LaunchAsync(ct);
        await using var runner = new PlaywrightScriptRunner(browser);
        var store = new ScriptStore(_scripts);
        var schema = SchemaJson.Create<Product>();

        await using (var agents = new CopilotAgentFactory(LocalOmniRoute.Options))
        {
            var authored = await Extractor(agents, browser, runner, store).ExtractAsync<Product>(site.Url, ct);

            Assert.Equal(ExtractionSource.Authored, authored.Source);
            Assert.Equal(authored.Script.Commit, Assert.Single(store.History(site.Url, schema)).Commit);
            AssertMatches(first, authored.Data);
            Assert.True(File.Exists(authored.Script.Path));
        }

        // An unreachable gateway proves the next run cannot have used a model.
        var second = ProductFixture.Random() with { OnSale = false };
        site.Html = second.Html;
        await using (var offline = new CopilotAgentFactory(LocalOmniRoute.Options with { BaseUrl = new Uri("http://127.0.0.1:1/v1") }))
        {
            var scripted = await Extractor(offline, browser, runner, store).ExtractAsync<Product>(site.Url, ct);

            Assert.Equal(ExtractionSource.StoredScript, scripted.Source);
            Assert.Single(store.History(site.Url, schema));
            AssertMatches(second, scripted.Data);
        }

        site.Html = second.RedesignedHtml;
        await using (var agents = new CopilotAgentFactory(LocalOmniRoute.Options))
        {
            var repaired = await Extractor(agents, browser, runner, store).ExtractAsync<Product>(site.Url, ct);

            Assert.Equal(ExtractionSource.Repaired, repaired.Source);
            var history = store.History(site.Url, schema);
            Assert.Equal(2, history.Count);
            Assert.Equal(repaired.Script.Commit, history[0].Commit);
            Assert.Contains("The previous script broke", history[0].Message, StringComparison.Ordinal);
            Assert.NotNull(repaired.Breakage);
            AssertMatches(second, repaired.Data);
        }
    }

    [Fact]
    public async Task ExtractAsync_WithRepairOff_ReportsTheBrokenScript()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        var fixture = ProductFixture.Random();
        await using var site = StaticPageServer.Start(fixture.RedesignedHtml);
        await using var browser = await TestBrowser.LaunchAsync(ct);
        await using var offline = new CopilotAgentFactory(LocalOmniRoute.Options with { BaseUrl = new Uri("http://127.0.0.1:1/v1") });
        var store = new ScriptStore(_scripts);
        store.Save(site.Url, SchemaJson.Create<Product>(), """
            await Page.GotoAsync(Url);
            var name = await Page.Locator("#product-name").CountAsync() == 0 ? null : await Page.Locator("#product-name").InnerTextAsync();
            return JsonSerializer.Serialize(new Dictionary<string, object?> { ["name"] = name });
            """);
        await using var runner = new PlaywrightScriptRunner(browser);
        var extractor = new ScriptedExtractor(new ExtractionScriptAuthor(offline, browser, runner), runner, store) { RepairBrokenScripts = false };

        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(() => extractor.ExtractAsync<Product>(site.Url, ct));

        Assert.Equal(ScriptFailure.NoData, broken.Failure);
    }

    [Fact]
    public async Task ExtractAsync_WhenTheRewriteBudgetIsSpent_ReportsTheBrokenScriptInsteadOfCallingTheAgent()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        var fixture = ProductFixture.Random();
        await using var site = StaticPageServer.Start(fixture.RedesignedHtml);
        await using var browser = await TestBrowser.LaunchAsync(ct);
        await using var offline = new CopilotAgentFactory(LocalOmniRoute.Options with { BaseUrl = new Uri("http://127.0.0.1:1/v1") });
        var store = new ScriptStore(_scripts);
        var schema = SchemaJson.Create<Product>();
        const string broken = """
            await Page.GotoAsync(Url);
            var name = await Page.Locator("#product-name").CountAsync() == 0 ? null : await Page.Locator("#product-name").InnerTextAsync();
            return JsonSerializer.Serialize(new Dictionary<string, object?> { ["name"] = name });
            """;
        store.Save(site.Url, schema, "return \"{}\";");
        store.Save(site.Url, schema, broken);
        await using var runner = new PlaywrightScriptRunner(browser);
        var extractor = Extractor(offline, browser, runner, store);
        extractor.MaxRewrites = 1;

        var thrown = await Assert.ThrowsAsync<ScriptBrokenException>(() => extractor.ExtractAsync<Product>(site.Url, ct));

        Assert.Equal(ScriptFailure.NoData, thrown.Failure);
        Assert.Equal(2, store.History(site.Url, schema).Count);
    }

    [Fact]
    public async Task ExtractAsync_RewritesAScriptThatKeepsThrowingAfterARedesign()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        await LocalOmniRoute.SkipUnlessReachableAsync(ct);
        var fixture = ProductFixture.Random() with { OnSale = true };
        await using var site = StaticPageServer.Start(fixture.RedesignedHtml);
        await using var browser = await TestBrowser.LaunchAsync(ct);
        var store = new ScriptStore(_scripts);
        var schema = SchemaJson.Create<Product>();
        // Waiting for an element the redesign removed makes the script throw rather than return empty data.
        store.Save(site.Url, schema, """
            await Page.GotoAsync(Url);
            await Page.Locator("#product-name").WaitForAsync(new LocatorWaitForOptions { Timeout = 2000 });
            return JsonSerializer.Serialize(new Dictionary<string, object?> { ["name"] = await Page.Locator("#product-name").InnerTextAsync() });
            """);
        await using var runner = new PlaywrightScriptRunner(browser);
        await using var agents = new CopilotAgentFactory(LocalOmniRoute.Options);

        var repaired = await Extractor(agents, browser, runner, store).ExtractAsync<Product>(site.Url, ct);

        Assert.Equal(ExtractionSource.Repaired, repaired.Source);
        Assert.Equal(ScriptFailure.Runtime, repaired.Breakage?.Failure);
        AssertMatches(fixture, repaired.Data);
        Assert.Equal(2, store.History(site.Url, schema).Count);
    }

    [Fact]
    public async Task ExtractAsync_RunsAStoredTemplateScriptOnAnotherPageWithoutAModelAndRecordsTheVerification()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        var fixture = ProductFixture.Random();
        await using var site = StaticPageServer.Start(fixture.Html);
        var first = new Uri(site.Url, "products/one");
        var second = new Uri(site.Url, "products/two");
        const string template = "127.0.0.1/products/**";
        await using var browser = await TestBrowser.LaunchAsync(ct);
        await using var runner = new PlaywrightScriptRunner(browser);
        await using var offline = new CopilotAgentFactory(LocalOmniRoute.Options with { BaseUrl = new Uri("http://127.0.0.1:1/v1") });
        var store = new ScriptStore(_scripts);
        var schema = SchemaJson.Create<Product>();
        var saved = store.Save(first, schema, """
            await Page.GotoAsync(Url);
            return JsonSerializer.Serialize(new Dictionary<string, object?> { ["name"] = await Page.Locator("#product-name").InnerTextAsync() });
            """, ["$.name"], template: template);

        var result = await Extractor(offline, browser, runner, store).ExtractAsync<Product>(second, template, ct);

        Assert.Equal(ExtractionSource.StoredScript, result.Source);
        Assert.Equal(fixture.Name, result.Data.Name);
        Assert.Equal(saved.Commit, result.Script.Commit);
        var history = store.History(second, schema, template);
        Assert.Equal(2, history.Count);
        Assert.StartsWith($"Verify script on {second}", history[0].Message, StringComparison.Ordinal);
        Assert.Equal([first.AbsoluteUri, second.AbsoluteUri], store.Find(second, schema, template)?.VerifiedUrls);
    }

    [Fact]
    public async Task ExtractAsync_AuthorsOnceForATemplateAndReusesTheScriptOnASecondPage()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        await LocalOmniRoute.SkipUnlessReachableAsync(ct);
        var firstPage = ProductFixture.Random();
        await using var site = StaticPageServer.Start(firstPage.Html);
        var first = new Uri(site.Url, "products/one");
        var second = new Uri(site.Url, "products/two");
        const string template = "127.0.0.1/products/**";
        await using var browser = await TestBrowser.LaunchAsync(ct);
        await using var runner = new PlaywrightScriptRunner(browser);
        var store = new ScriptStore(_scripts);

        await using (var agents = new CopilotAgentFactory(LocalOmniRoute.Options))
        {
            var authored = await Extractor(agents, browser, runner, store).ExtractAsync<Product>(first, template, ct);

            Assert.Equal(ExtractionSource.Authored, authored.Source);
            AssertMatches(firstPage, authored.Data);
        }

        // An unreachable gateway proves the second page cannot have used a model.
        var secondPage = ProductFixture.Random();
        site.Html = secondPage.Html;
        await using var offline = new CopilotAgentFactory(LocalOmniRoute.Options with { BaseUrl = new Uri("http://127.0.0.1:1/v1") });
        var scripted = await Extractor(offline, browser, runner, store).ExtractAsync<Product>(second, template, ct);

        Assert.Equal(ExtractionSource.StoredScript, scripted.Source);
        AssertMatches(secondPage, scripted.Data);
        Assert.Contains(second.AbsoluteUri, store.Find(second, SchemaJson.Create<Product>(), template)!.VerifiedUrls);
    }

    [Fact]
    public async Task ExtractPagesAsync_AcceptsAnEmptyNextLinkOnTheLastPageEvenWhenTheStoredScriptExpectedOne()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        var fixture = ProductFixture.Random();
        await using var site = StaticPageServer.Start(fixture.Html);
        await using var browser = await TestBrowser.LaunchAsync(ct);
        await using var runner = new PlaywrightScriptRunner(browser);
        await using var offline = new CopilotAgentFactory(LocalOmniRoute.Options with { BaseUrl = new Uri("http://127.0.0.1:1/v1") });
        var store = new ScriptStore(_scripts);
        var schema = SchemaJson.Parse("""
            {"type":"object","properties":{"name":{"type":["string","null"]},"nextPage":{"type":["string","null"]}}}
            """);
        store.Save(site.Url, schema, """
            await Page.GotoAsync(Url);
            var next = await Page.Locator("a.next").CountAsync() == 0 ? null : await Page.Locator("a.next").GetAttributeAsync("href");
            return JsonSerializer.Serialize(new Dictionary<string, object?> { ["name"] = await Page.Locator("#product-name").InnerTextAsync(), ["nextPage"] = next });
            """, ["$.name", "$.nextPage"]);
        var extractor = new ScriptedExtractor(new ExtractionScriptAuthor(offline, browser, runner), runner, store) { RepairBrokenScripts = false };

        var pages = new List<ScriptedExtraction<System.Text.Json.JsonElement>>();
        await foreach (var page in extractor.ExtractPagesAsync(site.Url, schema, _ => null, cancellationToken: ct))
        {
            pages.Add(page);
        }

        var only = Assert.Single(pages);
        Assert.Equal(ExtractionSource.StoredScript, only.Source);
        Assert.Equal(fixture.Name, only.Data.GetProperty("name").GetString());
    }

    private static ScriptedExtractor Extractor(CopilotAgentFactory agents, IBrowserSession browser, PlaywrightScriptRunner runner, ScriptStore store) =>
        new(new ExtractionScriptAuthor(agents, browser, runner), runner, store);

    private static void AssertMatches(ProductFixture expected, Product actual)
    {
        Assert.Equal(expected.Name, actual.Name);
        Assert.Equal(expected.Sku, actual.Sku);
        Assert.Equal(expected.Price, actual.Price);
        Assert.Equal(expected.Stock, actual.Stock);
        Assert.Equal(expected.OnSale, actual.OnSale ?? false);
        Assert.Null(actual.Ean);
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
}
