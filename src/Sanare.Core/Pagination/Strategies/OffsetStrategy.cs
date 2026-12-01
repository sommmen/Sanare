using System.Globalization;

namespace Sanare.Core.Pagination.Strategies;

public sealed class OffsetStrategy : IPaginationStrategy
{
    public NextPage ResolveNext(PageContext context)
    {
        var template = context.Spec.UrlTemplate;
        if (template is null || !template.Contains("{offset}", StringComparison.Ordinal) || !template.Contains("{limit}", StringComparison.Ordinal) || context.Spec.Limit is not > 0)
        {
            return NextPage.Failed("The Offset strategy requires a urlTemplate containing '{offset}' and a positive limit.");
        }

        var limit = context.Spec.Limit.Value;
        if (context.ItemCount == 0 || context.ItemCount < limit)
        {
            return NextPage.End;
        }

        var offset = (long)context.PageNumber * limit;
        var expanded = template
            .Replace("{offset}", offset.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{limit}", limit.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        return Uri.TryCreate(context.CurrentUrl, expanded, out var url)
            ? NextPage.To(url)
            : NextPage.Failed("The urlTemplate did not produce a valid URL.");
    }
}

