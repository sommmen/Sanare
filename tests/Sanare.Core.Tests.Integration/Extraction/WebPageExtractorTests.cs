using System.ComponentModel;
using Sanare.Core.Agents;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;

namespace Sanare.Core.Tests.Integration.Extraction;

[Collection(CloakBrowserCollection.Name)]
public class WebPageExtractorTests
{
    public sealed record ProductPage
    {
        [Description("The product name shown in the main heading.")]
        public string? Name { get; init; }

        [Description("The product's stock-keeping unit (SKU) code.")]
        public string? Sku { get; init; }

        [Description("The price as a number, without currency symbol.")]
        public decimal? Price { get; init; }

        [Description("The number of units in stock.")]
        public int? StockCount { get; init; }

        [Description("True when the product is marked as on sale.")]
        public bool? OnSale { get; init; }

        [Description("True when the product is marked as discontinued.")]
        public bool? Discontinued { get; init; }

        [Description("The product's barcode (EAN).")]
        public string? Ean { get; init; }
    }

    [Fact]
    public async Task ExtractAsync_FillsTheSchemaFromThePageAndLeavesMissingFieldsNull()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLOAKBROWSER_LICENSE_KEY")),
            "CLOAKBROWSER_LICENSE_KEY is not set.");
        await LocalOmniRoute.SkipUnlessReachableAsync(ct);

        var name = $"Widget {Guid.NewGuid().ToString("N")[..8]}";
        var sku = $"SKU-{Random.Shared.Next(10000, 99999)}";
        var stock = Random.Shared.Next(11, 999);
        var cents = Random.Shared.Next(100, 99999);
        var price = cents / 100m;
        await using var site = StaticPageServer.Start($$"""
            <!doctype html>
            <html lang="en">
            <head><title>{{name}}</title></head>
            <body>
              <h1>{{name}}</h1>
              <p>SKU: <span>{{sku}}</span></p>
              <p>Price: €{{price.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}}</p>
              <p>{{stock}} units in stock.</p>
              <p><strong>On sale this week!</strong></p>
            </body>
            </html>
            """);

        await using var browser = await Browser.BrowserAvailability.LaunchCloakBrowserOrSkipAsync(ct);
        await using var agents = new CopilotAgentFactory(LocalOmniRoute.Options);
        var extractor = new WebPageExtractor(agents, browser.Endpoint);

        var page = await extractor.ExtractAsync<ProductPage>(site.Url, ct);

        Assert.Equal(name, page.Name);
        Assert.Equal(sku, page.Sku);
        Assert.Equal(price, page.Price);
        Assert.Equal(stock, page.StockCount);
        Assert.True(page.OnSale);
        Assert.NotEqual(true, page.Discontinued);
        Assert.Null(page.Ean);
    }
}
