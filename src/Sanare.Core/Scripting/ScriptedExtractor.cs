using System.Text.Json;
using Microsoft.Extensions.AI;
using Sanare.Core.Extraction;

namespace Sanare.Core.Scripting;

/// <summary>How a <see cref="ScriptedExtractor"/> obtained its data.</summary>
public enum ExtractionSource
{
    /// <summary>A stored script ran; no model was called.</summary>
    StoredScript,

    /// <summary>No script existed, so the agent wrote one.</summary>
    Authored,

    /// <summary>The stored script broke, so the agent wrote a replacement.</summary>
    Repaired,
}

/// <summary>Data extracted from a page, with how it was obtained.</summary>
/// <param name="Data">The extracted data.</param>
/// <param name="Source">How the data was obtained.</param>
/// <param name="Script">The script that produced it.</param>
/// <param name="Breakage">Why the previous script broke, when it was repaired.</param>
/// <param name="Usage">What the agent run that authored or repaired the script cost, when the harness reports it; <see langword="null"/> when no model was called.</param>
public sealed record ScriptedExtraction<T>(T Data, ExtractionSource Source, StoredScript Script, ScriptBrokenException? Breakage = null, UsageDetails? Usage = null)
{
    /// <summary>Gets which fields of <see cref="Data"/> are filled and which values break their schema keywords, observed once per leaf path; see <see cref="ExtractionQuality"/>.</summary>
    /// <remarks>Set on every result <see cref="ScriptedExtractor"/> returns, whatever its <see cref="Source"/>; <see cref="ExtractionQuality.Empty"/> when built elsewhere.</remarks>
    public ExtractionQuality Quality { get; init; } = ExtractionQuality.Empty;

    /// <summary>Gets the script's health after this extraction: whether its fields are still filled and valid as often as they used to be; see <see cref="ScriptHealthStore"/>.</summary>
    /// <remarks>Set on every result <see cref="ScriptedExtractor"/> returns; <see cref="ScriptHealth.Healthy"/> when built elsewhere or when the health history could not be written.</remarks>
    public ScriptHealth Health { get; init; } = ScriptHealth.Healthy;
}

/// <summary>
/// Extracts a schema from a page by running a stored Playwright script, so repeated extraction costs no model tokens.
/// Scripts are stored per page template (see <see cref="ScriptStore"/>), so every page sharing a template runs the first
/// page's script and only a page where it breaks costs a model call. The agent is only called when no script exists yet, or when the stored script breaks and <see cref="RepairBrokenScripts"/>
/// is on and its <see cref="MaxRewrites"/> budget is not spent. The agent is given the broken script and the failure, so it patches rather than starts over. A script that no longer compiles or yields no, invalid or incomplete data is rewritten at once; one that throws
/// or times out is run once more first, because that can be a passing hiccup, and rewritten only if it fails again.
/// </summary>
public sealed class ScriptedExtractor(ExtractionScriptAuthor author, PlaywrightScriptRunner runner, ScriptStore store, ScriptHealthStore? healthStore = null)
{
    private readonly ScriptHealthStore _health = healthStore ?? new ScriptHealthStore(store.DefaultHealthDirectory);

    /// <summary>Gets or sets whether a broken script is replaced by a newly authored one. When off, the breakage is thrown.</summary>
    public bool RepairBrokenScripts { get; set; } = true;

    /// <summary>
    /// Gets or sets how many times one script may be rewritten within <see cref="RewriteWindow"/> before a break is thrown
    /// as a <see cref="ScriptBrokenException"/> instead of calling the agent again; <see langword="null"/> means no limit.
    /// A page that keeps changing, or a script that is wrong only some of the time, would otherwise cost a model call on every extraction.
    /// </summary>
    public int? MaxRewrites { get; set; } = 3;

    /// <summary>Gets or sets the period over which <see cref="MaxRewrites"/> counts rewrites of one script.</summary>
    public TimeSpan RewriteWindow { get; set; } = TimeSpan.FromDays(1);

    /// <summary>Extracts <typeparamref name="T"/> from <paramref name="url"/>; the schema is generated from the type.</summary>
    /// <exception cref="ScriptBrokenException">The stored script broke and <see cref="RepairBrokenScripts"/> is off.</exception>
    /// <exception cref="ScriptAuthoringException">The agent could not write a working script.</exception>
    public Task<ScriptedExtraction<T>> ExtractAsync<T>(Uri url, CancellationToken cancellationToken = default) =>
        ExtractAsync<T>(url, template: null, cancellationToken);

    /// <summary>Extracts <typeparamref name="T"/> from <paramref name="url"/>, sharing one script across the pages of a template.</summary>
    /// <param name="url">The page to extract from.</param>
    /// <param name="template">The page template whose script to reuse: a URL pattern such as <c>shop.example/products/**</c> or a key of your choosing, or <see langword="null"/> for one script per exact URL.</param>
    /// <param name="cancellationToken">Cancels extraction; required so a call passing only a token keeps binding to the overload without a template.</param>
    /// <exception cref="ScriptBrokenException">The stored script broke and <see cref="RepairBrokenScripts"/> is off.</exception>
    /// <exception cref="ScriptAuthoringException">The agent could not write a working script.</exception>
    public async Task<ScriptedExtraction<T>> ExtractAsync<T>(Uri url, string? template, CancellationToken cancellationToken)
    {
        var result = await ExtractAsync(url, SchemaJson.Create<T>(), template, cancellationToken).ConfigureAwait(false);
        var data = result.Data.Deserialize<T>(SchemaJson.Options)
            ?? throw new JsonException($"The extracted data could not be read as {typeof(T).Name}.");
        return new ScriptedExtraction<T>(data, result.Source, result.Script, result.Breakage, result.Usage) { Quality = result.Quality, Health = result.Health };
    }

    /// <summary>Extracts data matching an arbitrary JSON <paramref name="schema"/> from <paramref name="url"/>.</summary>
    /// <exception cref="ScriptBrokenException">The stored script broke and <see cref="RepairBrokenScripts"/> is off.</exception>
    /// <exception cref="ScriptAuthoringException">The agent could not write a working script.</exception>
    public Task<ScriptedExtraction<JsonElement>> ExtractAsync(Uri url, JsonElement schema, CancellationToken cancellationToken = default) =>
        ExtractAsync(url, schema, template: null, cancellationToken);

    /// <summary>Extracts data matching an arbitrary JSON <paramref name="schema"/> from <paramref name="url"/>, sharing one script across the pages of a template.</summary>
    /// <param name="url">The page to extract from.</param>
    /// <param name="schema">The JSON Schema of the data to extract.</param>
    /// <param name="template">The page template whose script to reuse: a URL pattern such as <c>shop.example/products/**</c> or a key of your choosing, or <see langword="null"/> for one script per exact URL.</param>
    /// <param name="cancellationToken">Cancels extraction; required so a call passing only a token keeps binding to the overload without a template.</param>
    /// <exception cref="ScriptBrokenException">The stored script broke and <see cref="RepairBrokenScripts"/> is off.</exception>
    /// <exception cref="ScriptAuthoringException">The agent could not write a working script.</exception>
    public Task<ScriptedExtraction<JsonElement>> ExtractAsync(
        Uri url,
        JsonElement schema,
        string? template,
        CancellationToken cancellationToken) =>
        ExtractAsync(url, schema, template, optionalPath: null, cancellationToken);

    private async Task<ScriptedExtraction<JsonElement>> ExtractAsync(
        Uri url,
        JsonElement schema,
        string? template,
        string? optionalPath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(url);

        var stored = store.Find(url, schema, template);
        if (stored is null)
        {
            return await AuthorAsync(url, schema, template, optionalPath, ExtractionSource.Authored, breakage: null, brokenScript: null, cancellationToken).ConfigureAwait(false);
        }

        ScriptBrokenException breakage;
        try
        {
            return await RunStoredAsync(stored, url, schema, template, optionalPath, cancellationToken).ConfigureAwait(false);
        }
        catch (ScriptBrokenException exception) when (RepairBrokenScripts)
        {
            breakage = exception;
        }

        // A blocked page says nothing about the script; rewriting it would cost a model call and replace a working script.
        if (breakage.Failure == ScriptFailure.Throttled)
        {
            throw breakage;
        }

        // A throw or timeout can be a passing network or site hiccup, so the script gets one more run before it is
        // rewritten. Removed elements also surface this way, which is why a second failure does count as a change.
        if (!PageProbablyChanged(breakage))
        {
            try
            {
                return await RunStoredAsync(stored, url, schema, template, optionalPath, cancellationToken).ConfigureAwait(false);
            }
            catch (ScriptBrokenException retryBreakage)
            {
                breakage = retryBreakage;
            }

            if (breakage.Failure == ScriptFailure.Throttled)
            {
                throw breakage;
            }
        }

        if (BrowserUnavailable(breakage))
        {
            throw breakage;
        }

        if (RewriteBudgetSpent(url, schema, template))
        {
            throw breakage;
        }

        return await AuthorAsync(url, schema, template, optionalPath, ExtractionSource.Repaired, breakage, stored.Script, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Returns the health of the script that extracts <typeparamref name="T"/> from <paramref name="url"/>, as last recorded, without extracting.</summary>
    /// <param name="url">A page of the template, or the page itself without one.</param>
    /// <param name="template">The page template the script is stored under.</param>
    /// <returns>The recorded health, or <see cref="ScriptHealth.Healthy"/> when none was recorded yet.</returns>
    /// <exception cref="ArgumentException"><paramref name="template"/> is a URL pattern that does not match <paramref name="url"/>.</exception>
    public ScriptHealth GetHealth<T>(Uri url, string? template = null) => GetHealth(url, SchemaJson.Create<T>(), template);

    /// <summary>Returns the health of the script that extracts <paramref name="schema"/> from <paramref name="url"/>, as last recorded, without extracting.</summary>
    /// <param name="url">A page of the template, or the page itself without one.</param>
    /// <param name="schema">The JSON Schema the script returns.</param>
    /// <param name="template">The page template the script is stored under.</param>
    /// <returns>The recorded health, or <see cref="ScriptHealth.Healthy"/> when none was recorded yet.</returns>
    /// <exception cref="ArgumentException"><paramref name="template"/> is a URL pattern that does not match <paramref name="url"/>.</exception>
    public ScriptHealth GetHealth(Uri url, JsonElement schema, string? template = null)
    {
        ArgumentNullException.ThrowIfNull(url);
        return _health.Get(ScriptStore.FileName(url, schema, ScriptTemplate.KeyFor(url, template)));
    }

    /// <summary>Extracts the same schema from each of <paramref name="urls"/> in turn, so one failing page does not stop the run.</summary>
    /// <param name="urls">The pages to extract from.</param>
    /// <param name="schema">The JSON Schema of the data to extract.</param>
    /// <param name="template">The page template whose script the pages share; the first page authors it and the rest reuse it. See <see cref="ExtractAsync(Uri, JsonElement, string?, CancellationToken)"/>.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>One result per page, in order. A page whose script broke or could not be written is reported in its result, not thrown.</returns>
    public Task<IReadOnlyList<BatchExtractionResult>> ExtractBatchAsync(
        IEnumerable<Uri> urls,
        JsonElement schema,
        string? template = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(urls);
        return ExtractionCrawler.ExtractBatchAsync(urls, (url, token) => ExtractAsync(url, schema, template, token), cancellationToken);
    }

    /// <summary>Extracts a paginated listing by following its "next page" link from one page to the next.</summary>
    /// <param name="url">The first page.</param>
    /// <param name="schema">The JSON Schema of each page's data, including the field that holds the next page's link.</param>
    /// <param name="nextPage">Reads the next page's link, absolute or relative to the current page, from a page's data; returns <see langword="null"/> on the last page.</param>
    /// <param name="template">The page template whose script every page shares; without one each page gets its own script.</param>
    /// <param name="maxPages">The most pages to extract.</param>
    /// <param name="nextPageField">The top-level schema field that holds the next page's link. It is empty on the last page, so it is not required of a script's output, even when the schema lists it in <c>required</c>; every other field still is.</param>
    /// <param name="cancellationToken">Cancels the crawl.</param>
    /// <remarks>
    /// The crawl also stops when a link is not http(s), leaves the first page's host or points at a page it already extracted.
    /// A page that cannot be extracted throws as <see cref="ExtractAsync(Uri, JsonElement, string?, CancellationToken)"/> does.
    /// </remarks>
    public IAsyncEnumerable<ScriptedExtraction<JsonElement>> ExtractPagesAsync(
        Uri url,
        JsonElement schema,
        Func<JsonElement, Uri?> nextPage,
        string? template = null,
        int maxPages = 10,
        string nextPageField = "nextPage",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(nextPage);
        ArgumentException.ThrowIfNullOrWhiteSpace(nextPageField);
        var optionalPath = $"$.{nextPageField}";
        return ExtractionCrawler.ExtractPagesAsync(url, (page, token) => ExtractAsync(page, schema, template, optionalPath, token), nextPage, maxPages, cancellationToken);
    }

    private bool RewriteBudgetSpent(Uri url, JsonElement schema, string? template) =>
        MaxRewrites is { } limit
        && store.CountRewrites(url, schema, RewriteWindow, template) >= limit;

    private async Task<ScriptedExtraction<JsonElement>> RunStoredAsync(
        StoredScript stored,
        Uri url,
        JsonElement schema,
        string? template,
        string? optionalPath,
        CancellationToken cancellationToken)
    {
        var expected = optionalPath is null ? stored.ExpectedFields : [.. stored.ExpectedFields.Where(path => path != optionalPath)];
        var data = await runner.RunAsync(stored.Script, url, schema, expected, OptionalPaths(optionalPath), timeout: null, cancellationToken)
            .ConfigureAwait(false);
        RecordVerification(url, schema, template);
        var quality = JsonSchemaChecker.Observe(data, schema, _health.Rules);
        return new ScriptedExtraction<JsonElement>(data, ExtractionSource.StoredScript, stored) { Quality = quality, Health = RecordHealth(stored, quality, url) };
    }

    // The data is already extracted; a health history that cannot be read or written must not fail the extraction.
    private ScriptHealth RecordHealth(StoredScript script, ExtractionQuality quality, Uri url)
    {
        try
        {
            return _health.Record(Path.GetFileName(script.Path), quality, url);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return ScriptHealth.Healthy;
        }
    }

    // The data is already extracted; failing to note which pages the script works on must not fail the extraction.
    private void RecordVerification(Uri url, JsonElement schema, string? template)
    {
        try
        {
            store.RecordVerification(url, schema, template);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or LibGit2Sharp.LibGit2SharpException)
        {
            // Best effort: the next successful run records the page again.
        }
    }

    // The runner words failures to open a browser page "The browser ..." and script failures "The script ..."; a dead
    // browser says nothing about the script, so it must not cost a rewrite.
    private static bool BrowserUnavailable(ScriptBrokenException breakage) =>
        breakage.Failure is ScriptFailure.Runtime or ScriptFailure.Timeout
        && breakage.Message.StartsWith("The browser ", StringComparison.Ordinal);

    private static bool PageProbablyChanged(ScriptBrokenException breakage) =>
        breakage.Failure is ScriptFailure.Compilation or ScriptFailure.NoData or ScriptFailure.MissingFields or ScriptFailure.InvalidOutput
            or ScriptFailure.RequiredFieldEmpty;

    private static string[]? OptionalPaths(string? optionalPath) => optionalPath is null ? null : [optionalPath];

    private async Task<ScriptedExtraction<JsonElement>> AuthorAsync(
        Uri url,
        JsonElement schema,
        string? template,
        string? optionalPath,
        ExtractionSource source,
        ScriptBrokenException? breakage,
        string? brokenScript,
        CancellationToken cancellationToken)
    {
        var failure = breakage is null ? null : $"{breakage.Failure}: {breakage.Message}";
        var authored = await author.AuthorAsync(url, schema, failure, brokenScript, OptionalPaths(optionalPath), cancellationToken).ConfigureAwait(false);
        var saved = store.Save(
            url,
            schema,
            authored.Script,
            [.. JsonSchemaChecker.FilledPaths(authored.SampleData)],
            failure is null ? null : $"The previous script broke on {url}: {failure}",
            template);
        var quality = JsonSchemaChecker.Observe(authored.SampleData, schema, _health.Rules);
        return new ScriptedExtraction<JsonElement>(authored.SampleData, source, saved, breakage, authored.Usage)
        {
            Quality = quality,
            Health = RecordHealth(saved, quality, url),
        };
    }
}
