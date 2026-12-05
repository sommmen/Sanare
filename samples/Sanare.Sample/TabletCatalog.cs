using System.ComponentModel;

namespace Sanare.Sample;

/// <summary>
/// The Lenovo tablet lister with every product card revealed. The descriptions double as instructions for the agent that
/// writes the script, because the cards only appear after scrolling and clicking the load-more button.
/// </summary>
[Description(
    "Every product card on this listing. Before navigating, set a 1366x768 viewport and an Accept-Language header of " +
    "'nl-NL,nl;q=0.9'. The page renders its first cards lazily while it is scrolled and has a 'Meer resultaten laden' " +
    "(load more results) button below the cards that adds about 20 cards per click. To collect them all, repeatedly " +
    "scroll towards the last card in steps of about 1000 pixels with a short random pause (100 to 300 ms), click the " +
    "load-more button when it is visible and wait until the card count grows, and stop when the count reaches the total " +
    "the page states, the button is gone and scrolling adds nothing, or the count stopped growing after three tries. " +
    "The whole script has a hard 60 second limit, so the reveal must finish within 40 seconds.")]
public sealed record TabletListing
{
    [Description("The total number of results the page states, such as 139 in '139 Overeenkomende resultaten'.")]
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

    [Description("The part number shown on the card after 'artikelnummer:', such as ZAEH0167SE.")]
    public string? ProductNumber { get; init; }

    [Description("The regular price exactly as shown, such as '€ 642,96': the struck-through price when the card shows a discount, otherwise the only price.")]
    public string? Price { get; init; }

    [Description("The price the customer pays now exactly as shown, such as '€ 419,01'; the same as Price when the card shows no discount.")]
    public string? DiscountedPrice { get; init; }

    [Description("The short description or key features the card shows, as one line of text.")]
    public string? ShortDescription { get; init; }
}

/// <summary>A Lenovo product detail page (PDP).</summary>
[Description(
    "A product detail page. Before navigating, set a 1366x768 viewport and an Accept-Language header of 'nl-NL,nl;q=0.9'. " +
    "Read the product's own price block, not prices of accessories, bundles or recommendations further down the page.")]
public sealed record TabletDetail
{
    [Description("The document title of the page.")]
    public string? PageTitle { get; init; }

    [Description("The product name in the page's main heading.")]
    public string? Name { get; init; }

    [Description("The product's part number as the page shows it, such as ZAEH0167SE.")]
    public string? ProductNumber { get; init; }

    [Description("The regular price of the product in the page's main price block exactly as shown, such as '€ 642,96': the struck-through price when a discount is shown, otherwise the only price.")]
    public string? Price { get; init; }

    [Description("The price the customer pays now in the page's main price block exactly as shown, such as '€ 419,01'; the same as Price when no discount is shown.")]
    public string? DiscountedPrice { get; init; }
}
