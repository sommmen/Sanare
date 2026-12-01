using Sanare.Core.Acquisition;
using Sanare.Core.Fixtures;

namespace Sanare.Core.Pagination;

public sealed record PageContent(Uri RequestedUrl, Uri FinalUrl, string Body, string ContentType);

public interface IPageSource
{
    ValueTask<PageContent> GetAsync(Uri url, CancellationToken cancellationToken = default);
}

public sealed class PageFetchException(string code, string message, Exception? innerException = null) : Exception(message, innerException)
{
    public string Code { get; } = code;
}

public sealed class FixturePageSource(IFixtureContentProvider fixtures, string sourceId) : IPageSource
{
    public ValueTask<PageContent> GetAsync(Uri url, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!fixtures.TryGet(sourceId, url, out var body))
        {
            throw new PageFetchException("SNR-FIX-001", "No fixture is available for this request.");
        }

        return ValueTask.FromResult(new PageContent(url, url, body, "text/html"));
    }
}

/// <summary>Adapts acquisition while preserving the caller's acquisition settings on every page.</summary>
public sealed class ContentAcquirerPageSource(IContentAcquirer acquirer, AcquisitionRequest request) : IPageSource
{
    public async ValueTask<PageContent> GetAsync(Uri url, CancellationToken cancellationToken = default)
    {
        try
        {
            var content = await acquirer.AcquireAsync(request with { Url = url }, cancellationToken).ConfigureAwait(false);
            return new PageContent(content.RequestedUrl, content.FinalUrl, content.Charset.GetString(content.Body.Span), content.ContentType);
        }
        catch (AcquisitionException exception)
        {
            throw new PageFetchException(exception.Code, exception.Message, exception);
        }
    }
}
