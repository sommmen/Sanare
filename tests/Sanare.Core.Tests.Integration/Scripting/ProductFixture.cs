using System.Globalization;

namespace Sanare.Core.Tests.Integration.Scripting;

/// <summary>A product page whose values are random, so a script can only return them by reading the page.</summary>
internal sealed record ProductFixture(string Name, string Sku, decimal Price, int Stock, bool OnSale)
{
    public static ProductFixture Random() => new(
        $"Widget {Guid.NewGuid().ToString("N")[..8]}",
        $"SKU-{System.Random.Shared.Next(10000, 99999)}",
        System.Random.Shared.Next(100, 99999) / 100m,
        System.Random.Shared.Next(11, 999),
        System.Random.Shared.Next(2) == 0);

    public string Html => $$"""
        <!doctype html>
        <html lang="en">
        <head><title>{{Name}}</title></head>
        <body>
          <main>
            <h1 id="product-name">{{Name}}</h1>
            <p>SKU: <span id="sku">{{Sku}}</span></p>
            <p>Price: <span id="price">€{{Price.ToString("0.00", CultureInfo.InvariantCulture)}}</span></p>
            <p><span id="stock">{{Stock}}</span> units in stock.</p>
            {{(OnSale ? "<p class=\"badge\">On sale this week!</p>" : "")}}
          </main>
        </body>
        </html>
        """;

    /// <summary>The same data in a redesigned page: different tags, ids and wording, as when a site changes.</summary>
    public string RedesignedHtml => $$"""
        <!doctype html>
        <html lang="en">
        <head><title>{{Name}} | Shop</title></head>
        <body>
          <article data-product>
            <div class="product-title">{{Name}}</div>
            <dl>
              <dt>Article number</dt><dd data-field="article">{{Sku}}</dd>
              <dt>Cost</dt><dd data-field="cost">{{Price.ToString("0.00", CultureInfo.InvariantCulture)}} EUR</dd>
              <dt>Available</dt><dd data-field="available">{{Stock}}</dd>
            </dl>
            {{(OnSale ? "<div class=\"promo\">Discounted</div>" : "")}}
          </article>
        </body>
        </html>
        """;
}

/// <summary>The schema the scripted tests extract. Every field is nullable.</summary>
public sealed record Product
{
    [System.ComponentModel.Description("The product name.")]
    public string? Name { get; init; }

    [System.ComponentModel.Description("The product's SKU or article number.")]
    public string? Sku { get; init; }

    [System.ComponentModel.Description("The price as a number, without currency.")]
    public decimal? Price { get; init; }

    [System.ComponentModel.Description("The number of units in stock.")]
    public int? Stock { get; init; }

    [System.ComponentModel.Description("True when the product is marked as on sale or discounted, false otherwise.")]
    public bool? OnSale { get; init; }

    [System.ComponentModel.Description("The product's barcode (EAN).")]
    public string? Ean { get; init; }
}
