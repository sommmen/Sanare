using Sanare.Core.Extraction;
using Sanare.Core.Scripting;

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
            () => runner.RunAsync(Script, site.Url, schema, ["$.name", "$.sku", "$.price", "$.stock"], cancellationToken: ct));
        Assert.Equal(ScriptFailure.NoData, broken.Failure);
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
