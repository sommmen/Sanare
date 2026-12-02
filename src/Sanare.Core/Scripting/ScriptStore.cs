using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sanare.Core.Scripting;

/// <summary>
/// Keeps authored extraction scripts on disk, one per page and schema, so later runs reuse them without a model.
/// Each script is a readable <c>.csx</c> file next to a <c>.json</c> file describing what it extracts.
/// </summary>
/// <param name="directory">The folder to keep scripts in. Keep it out of source control; scripts are generated.</param>
public sealed partial class ScriptStore(string directory)
{
    /// <summary>The default folder, relative to the working directory.</summary>
    public const string DefaultDirectory = ".sanare/scripts";

    private static readonly JsonSerializerOptions MetadataOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Gets the folder scripts are kept in.</summary>
    public string Directory { get; } = Path.GetFullPath(directory);

    /// <summary>Returns the stored script for <paramref name="url"/> and <paramref name="schema"/>, or <see langword="null"/>.</summary>
    public StoredScript? Find(Uri url, JsonElement schema)
    {
        var path = ScriptPath(url, schema);

        // Unreadable metadata or a concurrent Save/Delete counts as a miss so the script is re-authored rather than run unchecked.
        try
        {
            var metadata = JsonSerializer.Deserialize<ScriptMetadata>(File.ReadAllText(MetadataPath(path)), MetadataOptions);
            if (metadata is null)
            {
                return null;
            }

            return new StoredScript(path, File.ReadAllText(path), metadata.AuthoredAt, metadata.ExpectedFields ?? []);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Stores <paramref name="script"/> for <paramref name="url"/> and <paramref name="schema"/>, replacing any earlier one.</summary>
    /// <param name="url">The page the script extracts from.</param>
    /// <param name="schema">The schema the script returns.</param>
    /// <param name="script">The script source.</param>
    /// <param name="expectedFields">Paths the script filled when it was verified; a later run leaving one empty counts as broken.</param>
    public StoredScript Save(Uri url, JsonElement schema, string script, IReadOnlyList<string>? expectedFields = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(script);

        System.IO.Directory.CreateDirectory(Directory);
        var path = ScriptPath(url, schema);
        var authoredAt = DateTimeOffset.UtcNow;
        expectedFields ??= [];
        WriteAtomically(path, script);
        WriteAtomically(
            MetadataPath(path),
            JsonSerializer.Serialize(new ScriptMetadata(url.ToString(), schema, authoredAt, expectedFields), MetadataOptions));
        return new StoredScript(path, script, authoredAt, expectedFields);
    }

    /// <summary>Removes the stored script for <paramref name="url"/> and <paramref name="schema"/>, if any.</summary>
    public void Delete(Uri url, JsonElement schema)
    {
        var path = ScriptPath(url, schema);
        File.Delete(path);
        File.Delete(MetadataPath(path));
    }

    internal string ScriptPath(Uri url, JsonElement schema)
    {
        var key = $"{url.AbsoluteUri}\n{JsonSerializer.Serialize(schema)}";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..12];
        var name = UnsafeChars().Replace($"{url.Host}{url.AbsolutePath}", "-").Trim('-');
        return Path.Combine(Directory, $"{(name.Length > 60 ? name[..60] : name)}-{hash}.csx");
    }

    private static void WriteAtomically(string path, string content)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, content);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static string MetadataPath(string scriptPath) => Path.ChangeExtension(scriptPath, ".json");

    [GeneratedRegex("[^A-Za-z0-9]+")]
    private static partial Regex UnsafeChars();

    private sealed record ScriptMetadata(string Url, JsonElement Schema, DateTimeOffset AuthoredAt, IReadOnlyList<string>? ExpectedFields);
}

/// <summary>A script kept in a <see cref="ScriptStore"/>.</summary>
/// <param name="Path">The script file.</param>
/// <param name="Script">The script source.</param>
/// <param name="AuthoredAt">When the agent wrote it.</param>
/// <param name="ExpectedFields">Paths the script filled when it was verified.</param>
public sealed record StoredScript(string Path, string Script, DateTimeOffset AuthoredAt, IReadOnlyList<string> ExpectedFields);
