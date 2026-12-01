using System.Globalization;
using System.Text.RegularExpressions;

namespace Sanare.Core.Pagination.Strategies;

public sealed partial class PageNumberStrategy : IPaginationStrategy
{
    public NextPage ResolveNext(PageContext context)
    {
        var template = context.Spec.UrlTemplate;
        if (template is null || !template.Contains("{page}", StringComparison.Ordinal))
        {
            return NextPage.Failed("The PageNumber strategy requires a urlTemplate containing '{page}'.");
        }

        if (context.ItemCount == 0)
        {
            return NextPage.End;
        }

        var next = context.PageNumber + 1;
        if (ReadTotalPages(context) is { } total && next > total)
        {
            return NextPage.End;
        }

        return Uri.TryCreate(context.CurrentUrl, template.Replace("{page}", next.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal), out var url)
            ? NextPage.To(url)
            : NextPage.Failed("The urlTemplate did not produce a valid URL.");
    }

    private static int? ReadTotalPages(PageContext context)
    {
        var locator = context.Spec.TotalPagesLocator;
        if (string.IsNullOrWhiteSpace(locator))
        {
            return null;
        }

        var text = locator.StartsWith('/') ? PayloadReader.ReadScalar(context.Body, locator) : context.Document.SelectText(locator);
        if (text is null)
        {
            return null;
        }

        var matches = Digits().Matches(text);
        return matches.Count > 0 && int.TryParse(matches[^1].Value, CultureInfo.InvariantCulture, out var total) ? total : null;
    }

    [GeneratedRegex(@"\d+", RegexOptions.NonBacktracking)]
    private static partial Regex Digits();
}
