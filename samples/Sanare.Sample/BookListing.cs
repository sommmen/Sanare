using System.ComponentModel;

namespace Sanare.Sample;

/// <summary>One page of the books.toscrape.com catalogue, with the link to the next page so a crawl can follow it.</summary>
public sealed record BookListing
{
    [Description("Every book listed on the page, in page order.")]
    public List<ListedBook>? Books { get; init; }

    [Description("The href of the 'next' pagination link exactly as written in the page, or null on the last page.")]
    public string? NextPage { get; init; }
}

/// <summary>A book as it appears in a listing.</summary>
public sealed record ListedBook
{
    [Description("The book title.")]
    public string? Title { get; init; }

    [Description("The price exactly as shown, including the currency symbol.")]
    public string? Price { get; init; }
}
