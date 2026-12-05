using System.ComponentModel;

namespace Sanare.Sample;

/// <summary>
/// The sample schema: what a simple web page says about itself. <see cref="Title"/> is required, so a run that
/// leaves it null or blank fails and repairs the script; every other field is nullable.
/// </summary>
public sealed record WebPageInfo
{
    [Description("The page title from the <title> element.")]
    public required string Title { get; init; }

    [Description("The text of the main (first) heading on the page.")]
    public string? MainHeading { get; init; }

    [Description("A one-sentence summary of what the page says.")]
    public string? Summary { get; init; }

    [Description("The number of links on the page.")]
    public int? LinkCount { get; init; }

    [Description("The visible text of the first link on the page.")]
    public string? FirstLinkText { get; init; }

    [Description("True when the page has any input field or form.")]
    public bool? HasForm { get; init; }

    [Description("True when the page mentions that its domain is for use in documentation examples.")]
    public bool? IsForDocumentation { get; init; }

    [Description("The primary language of the page text as an ISO 639-1 code, such as 'en'.")]
    public string? Language { get; init; }
}
