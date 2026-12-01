using Sanare.Core.Runtime.Documents;
using Sanare.Abstractions.Plans;

namespace Sanare.Core.Pagination.Strategies;

/// <summary>Everything a strategy may inspect about the page just processed.</summary>
public sealed class PageContext(Uri currentUrl, Uri requestedUrl, string body, int pageNumber, int itemCount, PaginationSpec spec, string? previousCursor)
{
    private HtmlDocument? _document;

    public Uri CurrentUrl { get; } = currentUrl;

    public Uri RequestedUrl { get; } = requestedUrl;

    public string Body { get; } = body;

    public int PageNumber { get; } = pageNumber;

    /// <summary>Items extracted from the page before de-duplication.</summary>
    public int ItemCount { get; } = itemCount;

    public PaginationSpec Spec { get; } = spec;

    public string? PreviousCursor { get; } = previousCursor;

    public HtmlDocument Document => _document ??= new HtmlDocument(Body);
}

public enum NextPageKind { Next, End, Loop, Failed }

public sealed record NextPage(NextPageKind Kind, Uri? Url = null, string? Cursor = null, string? Code = null, string? Message = null)
{
    public static NextPage End { get; } = new(NextPageKind.End);

    public static NextPage To(Uri url, string? cursor = null) => new(NextPageKind.Next, url, cursor);

    public static NextPage Loop(string message) => new(NextPageKind.Loop, Message: message);

    public static NextPage Failed(string message, string code = "SNR-PAG-001") => new(NextPageKind.Failed, Code: code, Message: message);
}

/// <summary>Resolves the page after the one just processed.</summary>
public interface IPaginationStrategy
{
    NextPage ResolveNext(PageContext context);
}
