using System.Globalization;
using System.Text.Json;
using Sanare.Core.Extraction;

namespace Sanare.Core.Scripting;

/// <summary>A file a caller hands to a script, held in memory; the script can attach it to a file input by name but never sees a path.</summary>
/// <param name="FileName">The file name the page sees, with no directory part.</param>
/// <param name="MimeType">The MIME type the page sees.</param>
/// <param name="Content">The bytes, at most <see cref="ScriptInputs.MaxFileBytes"/>.</param>
public sealed record ScriptFile(string FileName, string MimeType, byte[] Content);

/// <summary>Thrown when script inputs are invalid: an oversized file, a bad file name or values that are not a JSON object or do not match the input schema.</summary>
public sealed class ScriptInputException : ArgumentException
{
    /// <summary>Initializes a new instance of the <see cref="ScriptInputException"/> class.</summary>
    /// <param name="message">What is wrong with the inputs.</param>
    public ScriptInputException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// The typed inputs of one extraction, passed next to the URL and the schema: values the script reads from its <c>Inputs</c>
/// global and named in-memory files it attaches to file inputs with <c>Files.AttachAsync</c>. One stored script serves every
/// value of the same shape; see <c>docs/extraction-schemas.md</c>.
/// </summary>
public sealed class ScriptInputs
{
    /// <summary>The largest file a script may be handed, in bytes.</summary>
    public const int MaxFileBytes = 5 * 1024 * 1024;

    /// <summary>Initializes a new instance of the <see cref="ScriptInputs"/> class.</summary>
    /// <param name="values">The values, a JSON object.</param>
    /// <param name="schema">The JSON Schema of the values, checked on every run and part of the script's identity; derived from the shape of <paramref name="values"/> when <see langword="null"/>.</param>
    public ScriptInputs(JsonElement values, JsonElement? schema = null)
    {
        Values = values;
        Schema = schema;
    }

    /// <summary>Gets inputs with no values and no files, which behave exactly like an extraction without inputs.</summary>
    public static ScriptInputs None => new(EmptyObject());

    /// <summary>Gets the values the script reads from <c>Inputs</c>. Must be a JSON object.</summary>
    public JsonElement Values { get; }

    /// <summary>Gets the explicit JSON Schema of <see cref="Values"/>, or <see langword="null"/> when it is derived from their shape.</summary>
    public JsonElement? Schema { get; }

    /// <summary>Gets the files by input name, which is what the script passes to <c>Files.AttachAsync</c>.</summary>
    public IDictionary<string, ScriptFile> Files { get; } = new Dictionary<string, ScriptFile>(StringComparer.Ordinal);

    /// <summary>Gets a value indicating whether there are no values, no files and no explicit schema.</summary>
    public bool IsEmpty => Schema is null && Files.Count == 0 && Values is { ValueKind: JsonValueKind.Object } values && !values.EnumerateObject().Any();

    /// <summary>Creates inputs from <paramref name="values"/>, serialized with <see cref="SchemaJson.Options"/>.</summary>
    /// <param name="values">An object whose properties are the values.</param>
    /// <param name="schema">The JSON Schema of the values, or <see langword="null"/> to derive it from their shape.</param>
    public static ScriptInputs From(object values, JsonElement? schema = null)
    {
        ArgumentNullException.ThrowIfNull(values);
        return new ScriptInputs(JsonSerializer.SerializeToElement(values, SchemaJson.Options), schema);
    }

    internal static JsonElement EmptyObject()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }

    internal bool HasValues => Values is { ValueKind: JsonValueKind.Object } values && values.EnumerateObject().Any();

    internal void Validate()
    {
        if (Values.ValueKind != JsonValueKind.Object)
        {
            throw new ScriptInputException($"Script input values must be a JSON object, not {Values.ValueKind}.");
        }

        foreach (var (name, file) in Files)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ScriptInputException("A file input needs a name.");
            }

            ArgumentNullException.ThrowIfNull(file);
            if (string.IsNullOrWhiteSpace(file.FileName) || file.FileName is "." or ".." || file.FileName.AsSpan().IndexOfAny('/', '\\') >= 0 || Path.GetFileName(file.FileName) != file.FileName)
            {
                throw new ScriptInputException($"File input '{name}' has the file name '{file.FileName}'; it must be a plain file name with no directory part.");
            }

            if (string.IsNullOrWhiteSpace(file.MimeType))
            {
                throw new ScriptInputException($"File input '{name}' ({file.FileName}) needs a MIME type.");
            }

            ArgumentNullException.ThrowIfNull(file.Content);
            if (file.Content.Length > MaxFileBytes)
            {
                throw new ScriptInputException(
                    $"File input '{name}' ({file.FileName}) is {(file.Content.Length / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture)} MB ({file.Content.Length} bytes); file inputs are limited to {MaxFileBytes / 1048576} MB.");
            }
        }

        if (Schema is { } schema)
        {
            // Check treats value keywords on optional properties as soft, so Observe supplies the violations a caller's input must not have.
            var problems = JsonSchemaChecker.Check(Values, schema)
                .Concat(JsonSchemaChecker.Observe(Values, schema).Issues.Select(issue => $"{issue.Path}: {issue.Reason} ({issue.Keyword})"))
                .ToList();
            if (problems.Count > 0)
            {
                throw new ScriptInputException($"The input values do not match the input schema:\n{string.Join('\n', problems)}");
            }
        }
    }
}
