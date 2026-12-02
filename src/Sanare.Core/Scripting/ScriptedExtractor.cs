using System.Text.Json;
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
public sealed record ScriptedExtraction<T>(T Data, ExtractionSource Source, StoredScript Script, ScriptBrokenException? Breakage = null);

/// <summary>
/// Extracts a schema from a page by running a stored Playwright script, so repeated extraction costs no model tokens.
/// The agent is only called when no script exists yet, or when the stored script breaks and <see cref="RepairBrokenScripts"/>
/// is on. A script that no longer compiles or yields no, invalid or incomplete data is rewritten at once; one that throws
/// or times out is run once more first, because that can be a passing hiccup, and rewritten only if it fails again.
/// </summary>
public sealed class ScriptedExtractor(ExtractionScriptAuthor author, PlaywrightScriptRunner runner, ScriptStore store)
{
    /// <summary>Gets or sets whether a broken script is replaced by a newly authored one. When off, the breakage is thrown.</summary>
    public bool RepairBrokenScripts { get; set; } = true;

    /// <summary>Extracts <typeparamref name="T"/> from <paramref name="url"/>; the schema is generated from the type.</summary>
    /// <exception cref="ScriptBrokenException">The stored script broke and <see cref="RepairBrokenScripts"/> is off.</exception>
    /// <exception cref="ScriptAuthoringException">The agent could not write a working script.</exception>
    public async Task<ScriptedExtraction<T>> ExtractAsync<T>(Uri url, CancellationToken cancellationToken = default)
    {
        var result = await ExtractAsync(url, SchemaJson.Create<T>(), cancellationToken).ConfigureAwait(false);
        var data = result.Data.Deserialize<T>(SchemaJson.Options)
            ?? throw new JsonException($"The extracted data could not be read as {typeof(T).Name}.");
        return new ScriptedExtraction<T>(data, result.Source, result.Script, result.Breakage);
    }

    /// <summary>Extracts data matching an arbitrary JSON <paramref name="schema"/> from <paramref name="url"/>.</summary>
    /// <exception cref="ScriptBrokenException">The stored script broke and <see cref="RepairBrokenScripts"/> is off.</exception>
    /// <exception cref="ScriptAuthoringException">The agent could not write a working script.</exception>
    public async Task<ScriptedExtraction<JsonElement>> ExtractAsync(
        Uri url,
        JsonElement schema,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);

        var stored = store.Find(url, schema);
        if (stored is null)
        {
            return await AuthorAsync(url, schema, ExtractionSource.Authored, breakage: null, cancellationToken).ConfigureAwait(false);
        }

        ScriptBrokenException breakage;
        try
        {
            return await RunStoredAsync(stored, url, schema, cancellationToken).ConfigureAwait(false);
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
                return await RunStoredAsync(stored, url, schema, cancellationToken).ConfigureAwait(false);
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

        return await AuthorAsync(url, schema, ExtractionSource.Repaired, breakage, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ScriptedExtraction<JsonElement>> RunStoredAsync(
        StoredScript stored,
        Uri url,
        JsonElement schema,
        CancellationToken cancellationToken)
    {
        var data = await runner.RunAsync(stored.Script, url, schema, stored.ExpectedFields, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return new ScriptedExtraction<JsonElement>(data, ExtractionSource.StoredScript, stored);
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
        ExtractionSource source,
        ScriptBrokenException? breakage,
        CancellationToken cancellationToken)
    {
        var failure = breakage is null ? null : $"{breakage.Failure}: {breakage.Message}";
        var authored = await author.AuthorAsync(url, schema, failure, cancellationToken).ConfigureAwait(false);
        var saved = store.Save(
            url,
            schema,
            authored.Script,
            [.. JsonSchemaChecker.FilledPaths(authored.SampleData)],
            failure is null ? null : $"The previous script broke: {failure}");
        return new ScriptedExtraction<JsonElement>(authored.SampleData, source, saved, breakage);
    }
}
