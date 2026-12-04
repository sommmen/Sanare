using System.ComponentModel;

namespace Sanare.Sample;

/// <summary>The detail page of one book on books.toscrape.com, a public scraping practice site. Every field is nullable.</summary>
public sealed record BookInfo
{
    [Description("The book title from the main heading.")]
    public string? Title { get; init; }

    [Description("The price exactly as shown, including the currency symbol.")]
    public string? Price { get; init; }

    [Description("The stock text, such as 'In stock (22 available)'.")]
    public string? Availability { get; init; }

    [Description("The star rating from 1 to 5.")]
    public int? StarRating { get; init; }

    [Description("The product description paragraph, or null when the book has none.")]
    public string? Description { get; init; }
}
