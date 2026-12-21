using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Sample;

namespace Sanare.Core.Tests.Integration.Scripting;

/// <summary>Runs a hand-written script in the stealth browser; no model is involved.</summary>
[Collection(CloakBrowserCollection.Name)]
public class PlaywrightScriptRunnerTests
{
    private const string Script = """
        await Page.GotoAsync(Url);
        async Task<string?> Text(string selector) =>
            await Page.Locator(selector).CountAsync() == 0 ? null : (await Page.Locator(selector).First.InnerTextAsync()).Trim();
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

    [Fact]
    public async Task RunAsync_ReadsTheCurrentPageOnEveryRunAndReportsALayoutChangeAsBroken()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        var schema = SchemaJson.Create<Product>();
        var first = ProductFixture.Random();
        await using var site = StaticPageServer.Start(first.Html);
        await using var browser = await TestBrowser.LaunchAsync(ct);
        await using var runner = new PlaywrightScriptRunner(browser);

        var data = await runner.RunAsync(Script, site.Url, schema, cancellationToken: ct);
        Assert.Equal(first.Name, data.GetProperty("name").GetString());
        Assert.Equal(first.Price, data.GetProperty("price").GetDecimal());

        var second = ProductFixture.Random();
        site.Html = second.Html;
        data = await runner.RunAsync(Script, site.Url, schema, cancellationToken: ct);
        Assert.Equal(second.Sku, data.GetProperty("sku").GetString());
        Assert.Equal(second.Stock, data.GetProperty("stock").GetInt32());

        site.Html = second.RedesignedHtml;
        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(
            () => runner.RunAsync(Script, site.Url, schema, cancellationToken: ct));
        Assert.Equal(ScriptFailure.NoData, broken.Failure);
    }

    [Fact]
    public async Task RunScriptAsync_ReturnsThePageTheScriptEndedOnWhetherItWorkedOrBroke()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        var schema = SchemaJson.Create<Product>();
        var product = ProductFixture.Random();
        await using var site = StaticPageServer.Start(product.Html);
        await using var browser = await TestBrowser.LaunchAsync(ct);
        await using var runner = new PlaywrightScriptRunner(browser);

        var run = await runner.RunScriptAsync(Script, site.Url, schema, null, ct);
        Assert.Contains(product.Name, run.PageHtml, StringComparison.Ordinal);

        site.Html = product.RedesignedHtml;
        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(() => runner.RunScriptAsync(Script, site.Url, schema, null, ct));
        Assert.NotNull(broken.PageHtml);
        Assert.DoesNotContain("id=\"product-name\"", broken.PageHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunScriptAsync_PassesInputsToTheScriptSoTwoValuesGiveTwoPricesFromOneScript()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        await using var site = StaticPageServer.Start(ConfiguratorPage.Html);
        await using var browser = await TestBrowser.LaunchAsync(ct);
        await using var runner = new PlaywrightScriptRunner(browser);
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"size":{"type":"string"},"price":{"type":"string"}},"required":["size","price"]}""");

        var small = await runner.RunScriptAsync(ConfiguratorScripts.PriceForSize, site.Url, schema, ScriptInputs.From(new { size = "S" }), null, ct);
        var large = await runner.RunScriptAsync(ConfiguratorScripts.PriceForSize, site.Url, schema, ScriptInputs.From(new { size = "L" }), null, ct);

        Assert.Equal("€ 19.00", small.Data.GetProperty("price").GetString());
        Assert.Equal("€ 39.00", large.Data.GetProperty("price").GetString());
    }

    [Fact]
    public async Task RunScriptAsync_GivesAScriptWithoutInputsAnEmptyInputsObject()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        await using var site = StaticPageServer.Start(ConfiguratorPage.Html);
        await using var browser = await TestBrowser.LaunchAsync(ct);
        await using var runner = new PlaywrightScriptRunner(browser);

        var run = await runner.RunScriptAsync(
            """return JsonSerializer.Serialize(new Dictionary<string, object?> { ["kind"] = Inputs.ValueKind.ToString(), ["count"] = Inputs.EnumerateObject().Count(), ["files"] = Files.Names.Count });""",
            site.Url,
            SchemaJson.Parse("""{"type":"object","properties":{"kind":{"type":"string"},"count":{"type":"integer"},"files":{"type":"integer"}}}"""),
            null,
            ct);

        Assert.Equal("Object", run.Data.GetProperty("kind").GetString());
        Assert.Equal(0, run.Data.GetProperty("count").GetInt32());
        Assert.Equal(0, run.Data.GetProperty("files").GetInt32());
    }

    [Fact]
    public async Task RunAsync_ReportsAScriptThatThrowsAsARuntimeFailure()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        await using var site = StaticPageServer.Start(ProductFixture.Random().Html);
        await using var browser = await TestBrowser.LaunchAsync(ct);

        await using var runner = new PlaywrightScriptRunner(browser);

        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(() => runner.RunAsync(
            "await Page.GotoAsync(Url); throw new InvalidOperationException(\"selector gone\");",
            site.Url,
            SchemaJson.Create<Product>(),
            cancellationToken: ct));

        Assert.Equal(ScriptFailure.Runtime, broken.Failure);
        Assert.Contains("selector gone", broken.Message, StringComparison.Ordinal);
    }
}
