using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Sanare.Core.Scripting;

/// <summary>The outcome of extracting one page of a batch: the data, or why the page could not be extracted.</summary>
/// <param name="Url">The page.</param>
/// <param name="Extraction">The extracted data, or <see langword="null"/> when the page failed.</param>
/// <param name="Failure">Why the page failed, or <see langword="null"/> when it succeeded.</param>
public sealed record BatchExtractionResult(Uri Url, ScriptedExtraction<JsonElement>? Extraction, Exception? Failure)
{
    /// <summary>Gets a value indicating whether the page was extracted.</summary>
    public bool Succeeded => Extraction is not null;
}

internal static class ExtractionCrawler
{
    public static async Task<IReadOnlyList<BatchExtractionResult>> ExtractBatchAsync(
        IEnumerable<Uri> urls,
        Func<Uri, CancellationToken, Task<ScriptedExtraction<JsonElement>>> extract,
        CancellationToken cancellationToken,
        Func<IAsyncDisposable?>? hold = null)
    {
        await using var held = hold?.Invoke();
        var results = new List<BatchExtractionResult>();
        foreach (var url in urls)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var extraction = await extract(url, cancellationToken).ConfigureAwait(false);
                results.Add(new BatchExtractionResult(url, extraction, null));
            }
            catch (Exception exception) when (exception is ScriptBrokenException or ScriptAuthoringException)
            {
                results.Add(new BatchExtractionResult(url, null, exception));
            }
        }

        return results;
    }

    // The next link comes from a page this application does not control, so it must stay on the start page's scheme,
    // host and port (http or https only) and may not revisit a page.
    public static IAsyncEnumerable<ScriptedExtraction<JsonElement>> ExtractPagesAsync(
        Uri start,
        Func<Uri, CancellationToken, Task<ScriptedExtraction<JsonElement>>> extract,
        Func<JsonElement, Uri?> nextPage,
        int maxPages,
        CancellationToken cancellationToken,
        Func<IAsyncDisposable?>? hold = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPages, 1);
        return CrawlAsync(start, extract, nextPage, maxPages, hold, cancellationToken);
    }

    private static async IAsyncEnumerable<ScriptedExtraction<JsonElement>> CrawlAsync(
        Uri start,
        Func<Uri, CancellationToken, Task<ScriptedExtraction<JsonElement>>> extract,
        Func<JsonElement, Uri?> nextPage,
        int maxPages,
        Func<IAsyncDisposable?>? hold,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var held = hold?.Invoke();
        var visited = new HashSet<Uri> { start };
        var current = start;
        for (var page = 0; page < maxPages; page++)
        {
            var extraction = await extract(current, cancellationToken).ConfigureAwait(false);
            yield return extraction;

            var next = nextPage(extraction.Data);
            if (next is null)
            {
                yield break;
            }

            var resolved = next.IsAbsoluteUri ? next : new Uri(current, next);
            if (resolved.Scheme is not ("http" or "https")
                || !string.Equals(resolved.Scheme, start.Scheme, StringComparison.OrdinalIgnoreCase)
                || resolved.Port != start.Port
                || !string.Equals(resolved.Host, start.Host, StringComparison.OrdinalIgnoreCase)
                || !visited.Add(resolved))
            {
                yield break;
            }

            current = resolved;
        }
    }
}
