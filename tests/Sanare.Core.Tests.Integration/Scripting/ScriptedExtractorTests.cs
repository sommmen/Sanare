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
        PlaywrightScriptRunnerTests.SkipUnlessCloakBrowser();
        await LocalOmniRoute.SkipUnlessReachableAsync(ct);

        var first = ProductFixture.Random() with { OnSale = true };
        await using var site = StaticPageServer.Start(first.Html);
        await using var browser = await CloakBrowserSession.LaunchAsync(cancellationToken: ct);
        var runner = new PlaywrightScriptRunner(browser);
        var store = new ScriptStore(_scripts);

        await using (var agents = new CopilotAgentFactory(LocalOmniRoute.Options))
        {
            var authored = await Extractor(agents, browser, runner, store).ExtractAsync<Product>(site.Url, ct);

            Assert.Equal(ExtractionSource.Authored, authored.Source);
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
            AssertMatches(second, scripted.Data);
        }

        site.Html = second.RedesignedHtml;
        await using (var agents = new CopilotAgentFactory(LocalOmniRoute.Options))
        {
            var repaired = await Extractor(agents, browser, runner, store).ExtractAsync<Product>(site.Url, ct);

            Assert.Equal(ExtractionSource.Repaired, repaired.Source);
            Assert.NotNull(repaired.Breakage);
            AssertMatches(second, repaired.Data);
        }
    }

    [Fact]
    public async Task ExtractAsync_WithRepairOff_ReportsTheBrokenScript()
    {
        var ct = TestContext.Current.CancellationToken;
        PlaywrightScriptRunnerTests.SkipUnlessCloakBrowser();
        var fixture = ProductFixture.Random();
        await using var site = StaticPageServer.Start(fixture.RedesignedHtml);
        await using var browser = await CloakBrowserSession.LaunchAsync(cancellationToken: ct);
        await using var offline = new CopilotAgentFactory(LocalOmniRoute.Options with { BaseUrl = new Uri("http://127.0.0.1:1/v1") });
        var store = new ScriptStore(_scripts);
        store.Save(site.Url, SchemaJson.Create<Product>(), """
            await Page.GotoAsync(Url);
            var name = await Page.Locator("#product-name").CountAsync() == 0 ? null : await Page.Locator("#product-name").InnerTextAsync();
            return JsonSerializer.Serialize(new Dictionary<string, object?> { ["name"] = name });
            """);
        var runner = new PlaywrightScriptRunner(browser);
        var extractor = new ScriptedExtractor(new ExtractionScriptAuthor(offline, browser), runner, store) { RepairBrokenScripts = false };

        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(() => extractor.ExtractAsync<Product>(site.Url, ct));

        Assert.Equal(ScriptFailure.NoData, broken.Failure);
    }

    private static ScriptedExtractor Extractor(CopilotAgentFactory agents, CloakBrowserSession browser, PlaywrightScriptRunner runner, ScriptStore store) =>
        new(new ExtractionScriptAuthor(agents, browser), runner, store);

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
            Directory.Delete(_scripts, recursive: true);
        }
    }
}
