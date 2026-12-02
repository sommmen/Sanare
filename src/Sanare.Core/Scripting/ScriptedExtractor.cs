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
/// The agent is only called when no script exists yet, or when the stored script breaks because the page probably changed
/// (it no longer compiles or yields no, invalid or incomplete data) and <see cref="RepairBrokenScripts"/> is on. Timeouts and
/// runtime errors are thrown as <see cref="ScriptBrokenException"/> without touching the stored script.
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

        try
        {
            var data = await runner.RunAsync(stored.Script, url, schema, stored.ExpectedFields, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return new ScriptedExtraction<JsonElement>(data, ExtractionSource.StoredScript, stored);
        }
        catch (ScriptBrokenException breakage) when (RepairBrokenScripts && PageProbablyChanged(breakage))
        {
            return await AuthorAsync(url, schema, ExtractionSource.Repaired, breakage, cancellationToken).ConfigureAwait(false);
        }
    }

    // Timeouts and runtime errors are often transient (network, navigation), so they are thrown instead of overwriting a good script.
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
