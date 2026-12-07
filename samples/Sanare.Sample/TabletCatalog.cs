using System.ComponentModel;

namespace Sanare.Sample;

/// <summary>
/// A tablet lister with every product card revealed. The descriptions double as instructions for the agent that writes
/// the script and hold only what is true for every vendor; <see cref="TabletVendor"/> adds the vendor's own locale,
/// viewport and lister behaviour to the schema's description, so one shape serves every site.
/// </summary>
[Description(
    "Every product card on this listing. The cards may only appear after scrolling or clicking a load-more button. To " +
    "collect them all, repeatedly scroll towards the last card in steps of about 1000 pixels with a short random pause " +
    "(100 to 300 ms), click a load-more button when the page has one and it is visible and wait until the card count grows, " +
    "and stop when the count reaches the total the page states, nothing more appears, or the count stopped growing after " +
    "three tries. A product shown more than once on the page, such as in a navigation menu and in a card, counts once. " +
    "The whole script has a hard 60 second limit, so the reveal must finish within 40 seconds.")]
public sealed record TabletListing
{
    [Description("The total number of results the page states, or null when it states none.")]
    public int? TotalResults { get; init; }

    [Description("Every product card after all cards were revealed, in page order, one entry per product.")]
    public List<ListedTablet>? Entries { get; init; }
}

/// <summary>A product card on the lister.</summary>
public sealed record ListedTablet
{
    [Description("The product name shown on the card.")]
    public string? Name { get; init; }

    [Description("The href of the card's product page link exactly as written in the page, without a #fragment.")]
    public string? Url { get; init; }

    [Description("The part number the card shows, or null when it shows none.")]
    public string? ProductNumber { get; init; }

    [Description("The regular price exactly as shown, such as '€ 642,96': the struck-through price when the card shows a discount, otherwise the only price. Null when the card shows no price.")]
    public string? Price { get; init; }

    [Description("The price the customer pays now exactly as shown, such as '€ 419,01'; the same as Price when the card shows no discount. Null when the card shows no price.")]
    public string? DiscountedPrice { get; init; }

    [Description("The short description or key features the card shows, as one line of text.")]
    public string? ShortDescription { get; init; }
}

/// <summary>A tablet product detail page (PDP).</summary>
[Description("A product detail page. Read the product's own price block, not prices of accessories, bundles or recommendations elsewhere on the page.")]
public sealed record TabletDetail
{
    [Description("The document title of the page.")]
    public string? PageTitle { get; init; }

    [Description("The product name in the page's main heading.")]
    public string? Name { get; init; }

    [Description("The product's part number as the page shows it, or null when it shows none.")]
    public string? ProductNumber { get; init; }

    [Description("The regular price of the product in the page's main price block exactly as shown, such as '€ 642,96': the struck-through price when a discount is shown, otherwise the only price. Null when the page shows no price.")]
    public string? Price { get; init; }

    [Description("The price the customer pays now in the page's main price block exactly as shown, such as '€ 419,01'; the same as Price when no discount is shown. Null when the page shows no price.")]
    public string? DiscountedPrice { get; init; }
}
