using System.Text.Json;
using System.Text.Json.Nodes;
using Sanare.Core.Extraction;

namespace Sanare.Sample;

/// <summary>
/// A tablet shop the <c>catalog</c> command can walk. The lister and product page types are shared by every vendor;
/// a vendor only adds its own locale, viewport and page behaviour to the instructions the agent reads with the schema.
/// </summary>
internal sealed record TabletVendor(
    string Key,
    string Name,
    string ListerUrl,
    string DetailTemplate,
    string AcceptLanguage,
    string Viewport,
    string ListerNotes,
    string DetailNotes)
{
    public static readonly TabletVendor Lenovo = new(
        "lenovo",
        "Lenovo NL",
        "https://www.lenovo.com/nl/nl/tablets/results/",
        "www.lenovo.com/nl/nl/p/**",
        "nl-NL,nl;q=0.9",
        "1366x768",
        "The page renders its first cards lazily while it is scrolled and has a 'Meer resultaten laden' (load more results) " +
        "button below the cards that adds about 20 cards per click. The total is stated as in '139 Overeenkomende resultaten'. " +
        "Each card shows the part number after 'artikelnummer:', such as ZAEH0167SE, and its prices.",
        "The part number is shown as in ZAEH0167SE; prices are in euros, such as '€ 419,01'.");

    public static readonly TabletVendor Honor = new(
        "honor",
        "Honor Benelux",
        "https://www.honor.com/benelux/tablets/",
        "www.honor.com/benelux/tablets/*",
        "nl-NL,nl;q=0.9",
        "1366x768",
        "The page has no load-more button and states no total. Collect the cards of the product series sections in the " +
        "page body, not the header navigation menu, and skip refurbished products, the comparison page and links that only " +
        "point at a #section of the lister. The cards may show no part number or price; leave those null then. The " +
        "ShortDescription is the line of key features under the product name.",
        "The page may show no part number or price, because the shop is a separate site; leave those null then. The product " +
        "name is the page's main heading, such as 'HONOR MagicPad4'.");

    public static IReadOnlyList<TabletVendor> All { get; } = [Lenovo, Honor];

    public static TabletVendor Find(string key) =>
        All.FirstOrDefault(vendor => vendor.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Unknown vendor '{key}'; use one of {string.Join(", ", All.Select(vendor => vendor.Key))}.", nameof(key));

    /// <summary>Gets the schema of <see cref="TabletListing"/> with this vendor's instructions appended to its description.</summary>
    public JsonElement ListingSchema() => Instruct(SchemaJson.Create<TabletListing>(), ListerNotes);

    /// <summary>Gets the schema of <see cref="TabletDetail"/> with this vendor's instructions appended to its description.</summary>
    public JsonElement DetailSchema() => Instruct(SchemaJson.Create<TabletDetail>(), DetailNotes);

    private JsonElement Instruct(JsonElement schema, string notes)
    {
        var node = JsonNode.Parse(schema.GetRawText())!.AsObject();
        var shared = node["description"]?.GetValue<string>();
        var vendor = $"Before navigating, set a {Viewport} viewport and an Accept-Language header of '{AcceptLanguage}'. {notes}";
        node["description"] = shared is null ? vendor : $"{shared} {vendor}";
        return JsonSerializer.SerializeToElement(node);
    }
}
