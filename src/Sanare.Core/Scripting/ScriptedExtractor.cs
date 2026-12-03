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
public sealed record ScriptedExtraction<T>(T Data, ExtractionSource Source, StoredScript Script, ScriptBrokenException? Breakage = null, UsageDetails? Usage = null);

/// <summary>
/// Extracts a schema from a page by running a stored Playwright script, so repeated extraction costs no model tokens.
/// Scripts are stored per page template (see <see cref="ScriptStore"/>), so every page sharing a template runs the first
/// page's script and only a page where it breaks costs a model call. The agent is only called when no script exists yet, or when the stored script breaks and <see cref="RepairBrokenScripts"/>
/// is on and its <see cref="MaxRewrites"/> budget is not spent. The agent is given the broken script and the failure, so it patches rather than starts over. A script that no longer compiles or yields no, invalid or incomplete data is rewritten at once; one that throws
/// or times out is run once more first, because that can be a passing hiccup, and rewritten only if it fails again.
/// </summary>
public sealed class ScriptedExtractor(ExtractionScriptAuthor author, PlaywrightScriptRunner runner, ScriptStore store)
{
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
        return new ScriptedExtraction<T>(data, result.Source, result.Script, result.Breakage, result.Usage);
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
    public async Task<ScriptedExtraction<JsonElement>> ExtractAsync(
        Uri url,
        JsonElement schema,
        string? template,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(url);

        var stored = store.Find(url, schema, template);
        if (stored is null)
        {
            return await AuthorAsync(url, schema, template, ExtractionSource.Authored, breakage: null, brokenScript: null, cancellationToken).ConfigureAwait(false);
        }

        ScriptBrokenException breakage;
        try
        {
            return await RunStoredAsync(stored, url, schema, template, cancellationToken).ConfigureAwait(false);
        }
        catch (ScriptBrokenException exception) when (RepairBrokenScripts)
        {
            breakage = exception;
        }

        // A throw or timeout can be a passing network or site hiccup, so the script gets one more run before it is
        // rewritten. Removed elements also surface this way, which is why a second failure does count as a change.
        if (!PageProbablyChanged(breakage))
        {
            try
            {
                return await RunStoredAsync(stored, url, schema, template, cancellationToken).ConfigureAwait(false);
            }
            catch (ScriptBrokenException retryBreakage)
            {
                breakage = retryBreakage;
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

        return await AuthorAsync(url, schema, template, ExtractionSource.Repaired, breakage, stored.Script, cancellationToken).ConfigureAwait(false);
    }

    private bool RewriteBudgetSpent(Uri url, JsonElement schema, string? template) =>
        MaxRewrites is { } limit
        && store.CountRewrites(url, schema, DateTimeOffset.UtcNow - RewriteWindow, template) >= limit;

    private async Task<ScriptedExtraction<JsonElement>> RunStoredAsync(
        StoredScript stored,
        Uri url,
        JsonElement schema,
        string? template,
        CancellationToken cancellationToken)
    {
        var data = await runner.RunAsync(stored.Script, url, schema, stored.ExpectedFields, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        RecordVerification(url, schema, template);
        return new ScriptedExtraction<JsonElement>(data, ExtractionSource.StoredScript, stored);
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
        breakage.Failure is ScriptFailure.Compilation or ScriptFailure.NoData or ScriptFailure.MissingFields or ScriptFailure.InvalidOutput;

    private async Task<ScriptedExtraction<JsonElement>> AuthorAsync(
        Uri url,
        JsonElement schema,
        string? template,
        ExtractionSource source,
        ScriptBrokenException? breakage,
        string? brokenScript,
        CancellationToken cancellationToken)
    {
        var failure = breakage is null ? null : $"{breakage.Failure}: {breakage.Message}";
        var authored = await author.AuthorAsync(url, schema, failure, brokenScript, cancellationToken).ConfigureAwait(false);
        var saved = store.Save(
            url,
            schema,
            authored.Script,
            [.. JsonSchemaChecker.FilledPaths(authored.SampleData)],
            failure is null ? null : $"The previous script broke on {url}: {failure}",
            template);
        return new ScriptedExtraction<JsonElement>(authored.SampleData, source, saved, breakage, authored.Usage);
    }
}
