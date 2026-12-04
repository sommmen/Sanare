using System.Text.Json;
using Microsoft.Extensions.AI;
using Sanare.Core.Agents;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Tests.Integration.Throttling;
using Sanare.Core.Tests.Support;

namespace Sanare.Core.Tests.Integration.Scripting;

/// <summary>
/// The write, reuse and repair flow with a scripted model in place of OmniRoute, on Playwright's Chromium, so it runs in CI
/// without a gateway or a CloakBrowser license.
/// </summary>
[Collection(ChromiumCollection.Name)]
public sealed class ScriptedExtractorOfflineTests : IDisposable
{
    private const string SubmitTool = "submit_script";

    private const string ScriptHeader = """
        await Page.GotoAsync(Url);
        async Task<string?> Text(string selector) =>
            await Page.Locator(selector).CountAsync() == 0 ? null : (await Page.Locator(selector).First.InnerTextAsync()).Trim();
        """;

    private const string OriginalScript = ScriptHeader + """

        var price = await Text("#price");
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["name"] = await Text("#product-name"),
            ["sku"] = await Text("#sku"),
            ["price"] = price is null ? null : decimal.Parse(price.TrimStart('€'), CultureInfo.InvariantCulture),
            ["stock"] = await Text("#stock") is { } stock ? int.Parse(stock, CultureInfo.InvariantCulture) : null,
            ["onSale"] = await Page.Locator(".badge").CountAsync() > 0,
            ["ean"] = null,
        });
        """;

    private const string PatchedScript = ScriptHeader + """

        var price = await Text("[data-field=cost]");
        var stock = await Text("[data-field=available]");
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["name"] = await Text(".product-title"),
            ["sku"] = await Text("[data-field=article]"),
            ["price"] = price is null ? null : decimal.Parse(price.Replace(" EUR", ""), CultureInfo.InvariantCulture),
            ["stock"] = stock is null ? null : int.Parse(stock, CultureInfo.InvariantCulture),
            ["onSale"] = await Page.Locator(".promo").CountAsync() > 0,
            ["ean"] = null,
        });
        """;

    private readonly string _scripts = Path.Combine(Path.GetTempPath(), $"sanare-offline-scripts-{Guid.NewGuid():N}");

    [Fact]
    public async Task ExtractAsync_AuthorsOnceThenRunsTheScriptWithoutAModelAndPatchesItWhenThePageChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = ProductFixture.Random() with { OnSale = true };
        await using var site = StaticPageServer.Start(first.Html);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var store = new ScriptStore(_scripts);
        var schema = SchemaJson.Create<Product>();
        var usage = new UsageDetails { InputTokenCount = 120, OutputTokenCount = 30 };

        var authoring = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(SubmitTool, OriginalScript, usage),
            ScriptedChatClient.Says("Submitted."));
        var authored = await Extractor(authoring, chromium, store).ExtractAsync<Product>(site.Url, ct);

        Assert.Equal(ExtractionSource.Authored, authored.Source);
        Assert.Equal(first.Name, authored.Data.Name);
        Assert.Equal(authored.Script.Commit, Assert.Single(store.History(site.Url, schema)).Commit);
        Assert.Equal(120, authored.Usage?.InputTokenCount);
        Assert.Equal(30, authored.Usage?.OutputTokenCount);

        var second = ProductFixture.Random() with { OnSale = false };
        site.Html = second.Html;
        var unused = new ScriptedChatClient();
        var scripted = await Extractor(unused, chromium, store).ExtractAsync<Product>(site.Url, ct);

        Assert.Equal(ExtractionSource.StoredScript, scripted.Source);
        Assert.Equal(second.Name, scripted.Data.Name);
        Assert.Empty(unused.Calls);

        site.Html = second.RedesignedHtml;
        var repairing = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(SubmitTool, PatchedScript),
            ScriptedChatClient.Says("Patched."));
        var repaired = await Extractor(repairing, chromium, store).ExtractAsync<Product>(site.Url, ct);

        Assert.Equal(ExtractionSource.Repaired, repaired.Source);
        Assert.Equal(ScriptFailure.NoData, repaired.Breakage?.Failure);
        Assert.Equal(second.Name, repaired.Data.Name);
        Assert.Equal(second.Price, repaired.Data.Price);
        Assert.Equal(2, store.History(site.Url, schema).Count);
        var prompt = string.Concat(repairing.Calls[0].Where(message => message.Role == ChatRole.User).Select(message => message.Text));
        Assert.Contains("#product-name", prompt, StringComparison.Ordinal);
        Assert.Contains("Patch it", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExtractAsync_WhenTheRewriteBudgetIsSpent_ReportsTheBrokenScriptWithoutCallingTheModel()
    {
        var ct = TestContext.Current.CancellationToken;
        var fixture = ProductFixture.Random();
        await using var site = StaticPageServer.Start(fixture.RedesignedHtml);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var store = new ScriptStore(_scripts);
        var schema = SchemaJson.Create<Product>();
        store.Save(site.Url, schema, "return \"{}\";");
        store.Save(site.Url, schema, OriginalScript);
        var model = new ScriptedChatClient();
        var extractor = Extractor(model, chromium, store);
        extractor.MaxRewrites = 1;

        var thrown = await Assert.ThrowsAsync<ScriptBrokenException>(() => extractor.ExtractAsync<Product>(site.Url, ct));

        Assert.Equal(ScriptFailure.NoData, thrown.Failure);
        Assert.Empty(model.Calls);
        Assert.Equal(2, store.History(site.Url, schema).Count);
    }

    [Fact]
    public async Task ExtractAsync_WhenTheModelOnlySubmitsAForbiddenScript_FailsAuthoringAndStoresNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = StaticPageServer.Start(ProductFixture.Random().Html);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var store = new ScriptStore(_scripts);
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(SubmitTool, """return System.IO.File.ReadAllText("secret.txt");"""),
            ScriptedChatClient.Says("I could not."));

        var exception = await Assert.ThrowsAsync<ScriptAuthoringException>(() => Extractor(model, chromium, store).ExtractAsync<Product>(site.Url, ct));

        Assert.StartsWith($"rejected ({ScriptFailure.Compilation})", exception.LastRejection, StringComparison.Ordinal);
        Assert.Null(store.Find(site.Url, SchemaJson.Create<Product>()));
    }

    private static ScriptedExtractor Extractor(ScriptedChatClient model, ThrottledChromium chromium, ScriptStore store)
    {
        var runner = new PlaywrightScriptRunner(chromium.Session);
        return new ScriptedExtractor(new ExtractionScriptAuthor(new ChatClientAgentFactory(model), chromium.Session, runner), runner, store);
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
