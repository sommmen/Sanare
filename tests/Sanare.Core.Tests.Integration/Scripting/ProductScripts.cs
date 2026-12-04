namespace Sanare.Core.Tests.Integration.Scripting;

/// <summary>Playwright scripts for <see cref="ProductFixture"/> pages, as a model would submit them, and the tool they are submitted through.</summary>
internal static class ProductScripts
{
    public const string SubmitTool = "submit_script";

    public const string Original = ScriptHeader + """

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

    public const string Patched = ScriptHeader + """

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

    private const string ScriptHeader = """
        await Page.GotoAsync(Url);
        async Task<string?> Text(string selector) =>
            await Page.Locator(selector).CountAsync() == 0 ? null : (await Page.Locator(selector).First.InnerTextAsync()).Trim();
        """;
}
