using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LibGit2Sharp;

namespace Sanare.Core.Scripting;

/// <summary>
/// Keeps authored extraction scripts in a local git repository, one per page and schema, so later runs reuse them
/// without a model. Each script is a readable <c>.csx</c> file next to a <c>.json</c> file describing what it extracts,
/// and every save or delete is one commit, so the repository's log is the history of every script.
/// </summary>
/// <remarks>
/// Scripts are read from the latest commit, not the working tree, so only committed scripts ever run. The repository
/// is created on first use. Keep it out of the host project's source control; scripts are generated.
/// </remarks>
/// <param name="directory">The repository folder.</param>
public sealed partial class ScriptStore(string directory)
{
    /// <summary>The default folder, relative to the working directory.</summary>
    public const string DefaultDirectory = ".sanare/scripts";

    private static readonly JsonSerializerOptions MetadataOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    // LibGit2Sharp repositories are not thread-safe, and two saves must not interleave their commits.
    private readonly Lock _gate = new();

    /// <summary>Gets the repository folder.</summary>
    public string Directory { get; } = Path.GetFullPath(directory);

    /// <summary>Returns the committed script for <paramref name="url"/> and <paramref name="schema"/>, or <see langword="null"/>.</summary>
    public StoredScript? Find(Uri url, JsonElement schema)
    {
        var name = FileName(url, schema);
        lock (_gate)
        {
            // An unreadable repository or metadata counts as a miss, so the script is re-authored rather than run unchecked.
            try
            {
                if (!Repository.IsValid(Directory))
                {
                    return null;
                }

                using var repository = new Repository(Directory);
                var commit = repository.Head.Tip;
                if (commit?[name]?.Target is not Blob script || commit[MetadataName(name)]?.Target is not Blob metadataBlob)
                {
                    return null;
                }

                var metadata = JsonSerializer.Deserialize<ScriptMetadata>(metadataBlob.GetContentText(), MetadataOptions);
                return metadata is null
                    ? null
                    : new StoredScript(
                        Path.Combine(Directory, name),
                        script.GetContentText(),
                        metadata.AuthoredAt,
                        metadata.ExpectedFields ?? [],
                        LastCommitTouching(repository, name)?.Sha ?? commit.Sha);
            }
            catch (Exception exception) when (exception is JsonException or LibGit2SharpException or IOException)
            {
                return null;
            }
        }
    }

    /// <summary>Stores and commits <paramref name="script"/> for <paramref name="url"/> and <paramref name="schema"/>, replacing any earlier one.</summary>
    /// <param name="url">The page the script extracts from.</param>
    /// <param name="schema">The schema the script returns.</param>
    /// <param name="script">The script source.</param>
    /// <param name="expectedFields">Paths the script filled when it was verified; a later run leaving one empty counts as broken.</param>
    /// <param name="reason">Why the script was written, recorded in the commit message, for example why the old one broke.</param>
    public StoredScript Save(
        Uri url,
        JsonElement schema,
        string script,
        IReadOnlyList<string>? expectedFields = null,
        string? reason = null)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentException.ThrowIfNullOrWhiteSpace(script);

        var name = FileName(url, schema);
        var authoredAt = DateTimeOffset.UtcNow;
        expectedFields ??= [];

        lock (_gate)
        {
            using var repository = Open();
            var replaces = repository.Head.Tip?[name] is not null;
            File.WriteAllText(Path.Combine(Directory, name), script);
            File.WriteAllText(
                Path.Combine(Directory, MetadataName(name)),
                JsonSerializer.Serialize(new ScriptMetadata(url.ToString(), schema, authoredAt, expectedFields), MetadataOptions));

            var subject = $"{(replaces ? "Rewrite" : "Add")} script for {url}";
            var commit = Commit(repository, [name, MetadataName(name)], reason is null ? subject : $"{subject}\n\n{reason}");
            return new StoredScript(Path.Combine(Directory, name), script, authoredAt, expectedFields, commit.Sha);
        }
    }

    /// <summary>Removes and commits the removal of the script for <paramref name="url"/> and <paramref name="schema"/>, if any.</summary>
    public void Delete(Uri url, JsonElement schema)
    {
        var name = FileName(url, schema);
        lock (_gate)
        {
            if (!Repository.IsValid(Directory))
            {
                return;
            }

            using var repository = new Repository(Directory);
            if (repository.Head.Tip?[name] is null)
            {
                return;
            }

            File.Delete(Path.Combine(Directory, name));
            File.Delete(Path.Combine(Directory, MetadataName(name)));
            Commit(repository, [name, MetadataName(name)], $"Remove script for {url}");
        }
    }

    /// <summary>Returns the commits that changed the script for <paramref name="url"/> and <paramref name="schema"/>, newest first.</summary>
    public IReadOnlyList<ScriptRevision> History(Uri url, JsonElement schema)
    {
        var name = FileName(url, schema);
        lock (_gate)
        {
            if (!Repository.IsValid(Directory))
            {
                return [];
            }

            using var repository = new Repository(Directory);
            return [.. CommitsTouching(repository, name)
                .Select(commit => new ScriptRevision(commit.Sha, commit.Author.When, commit.Message.TrimEnd()))];
        }
    }

    internal string ScriptPath(Uri url, JsonElement schema) => Path.Combine(Directory, FileName(url, schema));

    internal static string FileName(Uri url, JsonElement schema)
    {
        var key = $"{url.AbsoluteUri}\n{JsonSerializer.Serialize(schema)}";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..12];
        var name = UnsafeChars().Replace($"{url.Host}{url.AbsolutePath}", "-").Trim('-');
        return $"{(name.Length > 60 ? name[..60] : name)}-{hash}.csx";
    }

    private Repository Open()
    {
        if (!Repository.IsValid(Directory))
        {
            System.IO.Directory.CreateDirectory(Directory);
            Repository.Init(Directory);
        }

        return new Repository(Directory);
    }

    private static Commit Commit(Repository repository, IEnumerable<string> paths, string message)
    {
        var stagedPaths = paths.ToArray();

        // A fixed identity keeps commits working on machines without a git user configured, and marks them as generated.
        var signature = new Signature("Sanare", "sanare@localhost", DateTimeOffset.UtcNow);

        // Another process on the same repository can briefly hold the index lock; retry rather than lose an authored script.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Commands.Stage(repository, stagedPaths);
                return repository.Commit(message, signature, signature, new CommitOptions { AllowEmptyCommit = false });
            }
            catch (LockedFileException) when (attempt < 5)
            {
                Thread.Sleep(100 * attempt);
            }
        }
    }

    // The script exists at HEAD here, so the path-limited log's first entry is its last change, found natively.
    private static Commit? LastCommitTouching(Repository repository, string name) =>
        repository.Commits.QueryBy(name).FirstOrDefault()?.Commit;

    // The store only ever commits linearly, so each commit has at most one parent to compare the file against.
    // QueryBy follows a path's history only while it exists, so it misses the commit that deletes it.
    private static IEnumerable<Commit> CommitsTouching(Repository repository, string name) =>
        repository.Commits.Where(commit =>
            commit[name]?.Target.Sha != commit.Parents.FirstOrDefault()?[name]?.Target.Sha);

    private static string MetadataName(string scriptName) => Path.ChangeExtension(scriptName, ".json");

    [GeneratedRegex("[^A-Za-z0-9]+")]
    private static partial Regex UnsafeChars();

    private sealed record ScriptMetadata(string Url, JsonElement Schema, DateTimeOffset AuthoredAt, IReadOnlyList<string>? ExpectedFields);
}

/// <summary>A script kept in a <see cref="ScriptStore"/>.</summary>
/// <param name="Path">The script file in the repository's working tree.</param>
/// <param name="Script">The committed script source.</param>
/// <param name="AuthoredAt">When the agent wrote it.</param>
/// <param name="ExpectedFields">Paths the script filled when it was verified.</param>
/// <param name="Commit">The id of the commit that last changed the script.</param>
public sealed record StoredScript(string Path, string Script, DateTimeOffset AuthoredAt, IReadOnlyList<string> ExpectedFields, string Commit);

/// <summary>One commit in a script's history.</summary>
/// <param name="Commit">The commit id.</param>
/// <param name="When">When it was committed.</param>
/// <param name="Message">The commit message.</param>
public sealed record ScriptRevision(string Commit, DateTimeOffset When, string Message);
