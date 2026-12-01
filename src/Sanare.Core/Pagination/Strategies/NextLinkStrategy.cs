namespace Sanare.Core.Pagination.Strategies;

public sealed class NextLinkStrategy : IPaginationStrategy
{
    public NextPage ResolveNext(PageContext context)
    {
        var href = context.Document.SelectAttribute("link[rel=next]", "href");
        if (string.IsNullOrWhiteSpace(href) && !string.IsNullOrWhiteSpace(context.Spec.NextSelector))
        {
            var selector = context.Spec.NextSelector;
            href = context.Document.SelectAttribute(selector, "href");
        }

        if (string.IsNullOrWhiteSpace(href))
        {
            return NextPage.End;
        }

        if (!Uri.TryCreate(context.CurrentUrl, href.Trim(), out var next) || next.Scheme is not ("http" or "https"))
        {
            return NextPage.Failed("The next link did not produce a valid HTTP URL.");
        }

        // A disabled "next" control commonly points back at the current page.
        return SameRequest(next, context.CurrentUrl) || SameRequest(next, context.RequestedUrl) ? NextPage.End : NextPage.To(next);
    }

    internal static bool SameRequest(Uri left, Uri right) =>
        Uri.Compare(left, right, UriComponents.HttpRequestUrl, UriFormat.UriEscaped, StringComparison.Ordinal) == 0;
}


