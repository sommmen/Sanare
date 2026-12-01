namespace Sanare.Core.Pagination.Strategies;

public sealed class CursorStrategy : IPaginationStrategy
{
    public NextPage ResolveNext(PageContext context)
    {
        var template = context.Spec.UrlTemplate;
        if (template is null || !template.Contains("{cursor}", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(context.Spec.CursorPointer))
        {
            return NextPage.Failed("The Cursor strategy requires a urlTemplate containing '{cursor}' and a cursorPointer.");
        }

        if (!PayloadReader.LooksLikeJson(context.Body))
        {
            return NextPage.Failed("The Cursor strategy requires a JSON payload.");
        }

        var token = PayloadReader.ReadScalar(context.Body, context.Spec.CursorPointer);
        if (string.IsNullOrEmpty(token))
        {
            return NextPage.End;
        }

        if (string.Equals(token, context.PreviousCursor, StringComparison.Ordinal))
        {
            return NextPage.Loop("The cursor repeated the previous token.");
        }

        var expanded = template.Replace("{cursor}", Uri.EscapeDataString(token), StringComparison.Ordinal);
        return Uri.TryCreate(context.CurrentUrl, expanded, out var url)
            ? NextPage.To(url, token)
            : NextPage.Failed("The urlTemplate did not produce a valid URL.");
    }
}
