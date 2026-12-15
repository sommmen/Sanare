using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LibGit2Sharp;

namespace Sanare.Core.Scripting;

/// <summary>
/// Keeps authored extraction scripts in a local git repository, one per page template (or page) and schema, so later
/// runs reuse them without a model. Each script is a readable <c>.csx</c> file next to a <c>.json</c> file describing what
/// it extracts, and every save, verification or delete is one commit, so the repository's log is the history of every script.
/// </summary>
/// <remarks>
/// <para>
/// Scripts are read from the latest commit, not the working tree, so only committed scripts ever run. The repository
/// is created on first use. Keep it out of the host project's source control; scripts are generated.
/// </para>
/// <para>
/// A <em>template</em> names the pages that share one layout: a URL pattern over host and path such as
/// <c>www.lenovo.com/nl/nl/p/tablets/**</c> (<c>*</c> matches within a path segment, <c>**</c> across segments), or any
/// other text the caller chooses as a key. Scripts stored under a template run on every page of it; without one, a script
/// belongs to its exact URL.
/// </para>
/// <para>
/// Writes are safe across threads, store instances and processes on the same folder: each takes a lock file inside
/// <c>.git</c> first. Reads are lock-free. With a <c>remote</c>, every write first merges what the remote has and then
/// pushes, and <see cref="Sync()"/> does the same on demand; sync never fails a write, see <see cref="LastSyncError"/>.
/// </para>
/// </remarks>
/// <param name="directory">The repository folder.</param>
/// <param name="remote">A git remote URL or path to share scripts through, or <see langword="null"/> to keep them local. Only credential-less remotes are supported.</param>
/// <param name="timeProvider">The clock used for authoring and verification times, or <see langword="null"/> for the system clock.</param>
public sealed partial class ScriptStore(string directory, string? remote = null, TimeProvider? timeProvider = null)
{
    /// <summary>The default folder, relative to the working directory.</summary>
    public const string DefaultDirectory = ".sanare/scripts";

    private const string RewriteSubject = "Rewrite script for ";

    /// <summary>The commit message trailer that names the agent session that wrote a script.</summary>
    public const string SessionTrailer = "Sanare-Session";

    private const string RemoteName = "origin";
    private const int MaxVerifiedUrls = 20;
    private static readonly TimeSpan VerificationRefresh = TimeSpan.FromDays(1);
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions MetadataOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    // LibGit2Sharp repositories are not thread-safe, and two saves must not interleave their commits.
    private readonly Lock _gate = new();
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Dictionary<string, string> _authoringCommits = [];
    private string? _authoringCommitsHead;

    /// <summary>Gets the repository folder.</summary>
    public string Directory { get; } = Path.GetFullPath(directory);

    /// <summary>Gets why the last sync with the remote failed, or <see langword="null"/> when it succeeded or there is no remote.</summary>
    public string? LastSyncError { get; private set; }

    /// <summary>Returns the committed script for <paramref name="schema"/> on <paramref name="url"/>'s <paramref name="template"/>, or <see langword="null"/>.</summary>
    /// <param name="url">The page being extracted.</param>
    /// <param name="schema">The schema the script returns.</param>
    /// <param name="template">The page template, or <see langword="null"/> for a script of this exact URL.</param>
    /// <exception cref="ArgumentException"><paramref name="template"/> is a URL pattern that does not match <paramref name="url"/>.</exception>
    public StoredScript? Find(Uri url, JsonElement schema, string? template = null) => Find(url, schema, template, null);

    /// <summary>Returns the committed script for <paramref name="schema"/> and the shape of <paramref name="inputs"/> on <paramref name="url"/>'s <paramref name="template"/>, or <see langword="null"/>.</summary>
    /// <param name="url">The page being extracted.</param>
    /// <param name="schema">The schema the script returns.</param>
    /// <param name="inputs">The inputs of the extraction; only their shape and file input names select the script, never their values or file bytes.</param>
    /// <param name="template">The page template, or <see langword="null"/> for a script of this exact URL.</param>
    /// <exception cref="ArgumentException"><paramref name="template"/> is a URL pattern that does not match <paramref name="url"/>.</exception>
    public StoredScript? Find(Uri url, JsonElement schema, ScriptInputs inputs, string? template) => Find(url, schema, template, inputs);

    internal StoredScript? Find(Uri url, JsonElement schema, string? template, ScriptInputs? inputs)
    {
        var name = FileName(url, schema, ScriptTemplate.KeyFor(url, template), ScriptInputSignature.For(inputs));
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
                    : ToStoredScript(name, script.GetContentText(), metadata, AuthoringCommit(repository, commit, name));
            }
            catch (Exception exception) when (exception is JsonException or LibGit2SharpException or IOException)
            {
                return null;
            }
        }
    }

    /// <summary>Stores and commits <paramref name="script"/> for <paramref name="schema"/> on <paramref name="url"/>'s <paramref name="template"/>, replacing any earlier one.</summary>
    /// <param name="url">The page the script was verified on.</param>
    /// <param name="schema">The schema the script returns.</param>
    /// <param name="script">The script source.</param>
    /// <param name="reason">Why the script was written, recorded in the commit message, for example why the old one broke.</param>
    /// <param name="template">The page template, or <see langword="null"/> for a script of this exact URL.</param>
    /// <param name="sessionId">The id of the agent run that wrote the script, added to the commit message as a <c>Sanare-Session</c> trailer; see <see cref="SessionLog"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="template"/> is a URL pattern that does not match <paramref name="url"/>.</exception>
    public StoredScript Save(
        Uri url,
        JsonElement schema,
        string script,
        string? reason = null,
        string? template = null,
        string? sessionId = null) => Save(url, schema, script, reason, template, sessionId, null);

    internal StoredScript Save(
        Uri url,
        JsonElement schema,
        string script,
        string? reason,
        string? template,
        string? sessionId,
        ScriptInputs? inputs)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentException.ThrowIfNullOrWhiteSpace(script);

        var key = ScriptTemplate.KeyFor(url, template);
        var signature = ScriptInputSignature.For(inputs);
        var name = FileName(url, schema, key, signature);
        var authoredAt = _time.GetUtcNow();
        var metadata = new ScriptMetadata(url.ToString(), schema, authoredAt, key, [url.AbsoluteUri], authoredAt, InputSchema: ScriptInputSignature.Describe(inputs));

        return Write(repository =>
        {
            var replaces = repository.Head.Tip?[name] is not null;
            File.WriteAllText(Path.Combine(Directory, name), script);
            WriteMetadata(name, metadata);

            var subject = $"{(replaces ? RewriteSubject : "Add script for ")}{key ?? url.ToString()}";
            var verified = $"Verified on {url}";
            var trailer = string.IsNullOrWhiteSpace(sessionId) ? null : $"{SessionTrailer}: {sessionId.Trim()}";
            var message = string.Join("\n\n", new[] { subject, reason, verified, trailer }.Where(part => part is not null));
            var commit = Commit(repository, [name, MetadataName(name)], message);
            return ToStoredScript(name, script, metadata, commit.Sha);
        });
    }

    /// <summary>
    /// Notes that the stored script just ran successfully on <paramref name="url"/>. A page the script has not been seen on
    /// is added to its verified pages in a commit of its own; a page already listed only refreshes the last verified time,
    /// at most once a day, so pruning does not remove a script that is still working.
    /// </summary>
    /// <returns><see langword="true"/> when a commit was made.</returns>
    public bool RecordVerification(Uri url, JsonElement schema, string? template = null) => RecordVerification(url, schema, null, template);

    internal bool RecordVerification(Uri url, JsonElement schema, ScriptInputs? inputs, string? template)
    {
        ArgumentNullException.ThrowIfNull(url);

        var key = ScriptTemplate.KeyFor(url, template);
        var name = FileName(url, schema, key, ScriptInputSignature.For(inputs));

        // Most runs change nothing, so decide from the local commit first and skip the lock and the remote entirely.
        if (!NeedsVerification(name, url))
        {
            return false;
        }

        return Write(repository =>
        {
            if (ReadMetadata(repository, name) is not { } metadata || !NeedsVerification(metadata, url))
            {
                return false;
            }

            var now = _time.GetUtcNow();
            var verified = metadata.VerifiedUrls ?? [];
            var isNewPage = !verified.Contains(url.AbsoluteUri, StringComparer.Ordinal);

            var urls = isNewPage ? [.. verified, url.AbsoluteUri] : verified;
            WriteMetadata(name, metadata with { VerifiedUrls = [.. urls.TakeLast(MaxVerifiedUrls)], VerifiedAt = now });
            Commit(repository, [MetadataName(name)], isNewPage ? $"Verify script on {url}" : $"Refresh verification of script for {url}");
            return true;
        });
    }

    /// <summary>Removes <paramref name="url"/> from the pages the script is verified on, in a commit of its own, so a page whose data was rejected is not counted as one the script works on.</summary>
    /// <returns><see langword="true"/> when a commit was made; <see langword="false"/> when there is no script or it was not verified on the page.</returns>
    public bool Unverify(Uri url, JsonElement schema, string? template = null) => Unverify(url, schema, null, template);

    internal bool Unverify(Uri url, JsonElement schema, ScriptInputs? inputs, string? template)
    {
        ArgumentNullException.ThrowIfNull(url);

        var name = FileName(url, schema, ScriptTemplate.KeyFor(url, template), ScriptInputSignature.For(inputs));
        if (!Repository.IsValid(Directory))
        {
            return false;
        }

        return Write(repository =>
        {
            if (ReadMetadata(repository, name) is not { } metadata || !(metadata.VerifiedUrls ?? []).Contains(url.AbsoluteUri, StringComparer.Ordinal))
            {
                return false;
            }

            WriteMetadata(name, metadata with { VerifiedUrls = [.. metadata.VerifiedUrls!.Where(verified => verified != url.AbsoluteUri)] });
            Commit(repository, [MetadataName(name)], $"Unverify script on {url}");
            return true;
        });
    }

    /// <summary>Removes and commits the removal of the script for <paramref name="schema"/> on <paramref name="url"/>'s <paramref name="template"/>, if any.</summary>
    public void Delete(Uri url, JsonElement schema, string? template = null) => Delete(url, schema, template, null);

    /// <summary>Removes and commits the removal of the script for <paramref name="schema"/> on <paramref name="url"/>'s <paramref name="template"/>, if any, and deletes its fixtures.</summary>
    /// <param name="url">The page the script was verified on.</param>
    /// <param name="schema">The schema the script returns.</param>
    /// <param name="template">The page template, or <see langword="null"/> for a script of this exact URL.</param>
    /// <param name="fixtures">The fixture store whose files to remove, or <see langword="null"/> for the one in <see cref="DefaultFixtureDirectory"/>.</param>
    public void Delete(Uri url, JsonElement schema, string? template, FixtureStore? fixtures) => Delete(url, schema, null, template, fixtures);

    internal void Delete(Uri url, JsonElement schema, ScriptInputs? inputs, string? template, FixtureStore? fixtures)
    {
        var key = ScriptTemplate.KeyFor(url, template);
        var name = FileName(url, schema, key, ScriptInputSignature.For(inputs));
        if (!Repository.IsValid(Directory))
        {
            return;
        }

        Write(repository =>
        {
            if (repository.Head.Tip?[name] is null)
            {
                return false;
            }

            File.Delete(Path.Combine(Directory, name));
            File.Delete(Path.Combine(Directory, MetadataName(name)));
            Commit(repository, [name, MetadataName(name)], $"Remove script for {key ?? url.ToString()}");
            (fixtures ?? new FixtureStore(DefaultFixtureDirectory)).Remove([name]);
            return true;
        });
    }

    /// <summary>Lists every committed script with the page or template it belongs to and when it was authored and last verified, ordered by host, then key.</summary>
    /// <returns>The scripts in the latest commit, or an empty list while the repository does not exist.</returns>
    public IReadOnlyList<StoredScriptInfo> List()
    {
        lock (_gate)
        {
            if (!Repository.IsValid(Directory))
            {
                return [];
            }

            using var repository = new Repository(Directory);
            return [.. ReadMetadata(repository)
                .Select(entry => ToInfo(entry.ScriptName, entry.Metadata))
                .OrderBy(info => info.Host, StringComparer.Ordinal)
                .ThenBy(info => info.Key, StringComparer.Ordinal)
                .ThenBy(info => info.File, StringComparer.Ordinal)];
        }
    }

    /// <summary>
    /// Removes every script that was last verified, or if it never was, authored, longer than <paramref name="unusedFor"/> ago,
    /// in one commit, so scripts for pages that no longer exist do not pile up. The health file of each removed script goes with it.
    /// </summary>
    /// <param name="unusedFor">How long a script may go unverified.</param>
    /// <param name="health">The health store whose files to remove, or <see langword="null"/> for the one in <see cref="DefaultHealthDirectory"/>.</param>
    /// <returns>The number of scripts removed.</returns>
    public int Prune(TimeSpan unusedFor, ScriptHealthStore? health = null) => Prune(unusedFor, health, null);

    /// <summary>
    /// Removes every script that was last verified, or if it never was, authored, longer than <paramref name="unusedFor"/> ago,
    /// in one commit. The health file and the fixtures of each removed script go with it.
    /// </summary>
    /// <param name="unusedFor">How long a script may go unverified.</param>
    /// <param name="health">The health store whose files to remove, or <see langword="null"/> for the one in <see cref="DefaultHealthDirectory"/>.</param>
    /// <param name="fixtures">The fixture store whose files to remove, or <see langword="null"/> for the one in <see cref="DefaultFixtureDirectory"/>.</param>
    /// <returns>The number of scripts removed.</returns>
    public int Prune(TimeSpan unusedFor, ScriptHealthStore? health, FixtureStore? fixtures)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(unusedFor, TimeSpan.Zero);

        if (!Repository.IsValid(Directory))
        {
            return 0;
        }

        return Write(repository =>
        {
            var cutoff = _time.GetUtcNow() - unusedFor;
            var stale = ReadMetadata(repository)
                .Where(entry => (entry.Metadata.VerifiedAt ?? entry.Metadata.AuthoredAt) < cutoff)
                .Select(entry => entry.ScriptName)
                .ToList();

            if (stale.Count == 0)
            {
                return 0;
            }

            var paths = stale.SelectMany(name => new[] { name, MetadataName(name) }).ToArray();
            foreach (var path in paths)
            {
                File.Delete(Path.Combine(Directory, path));
            }

            Commit(repository, paths, $"Prune {stale.Count} unused script{(stale.Count == 1 ? "" : "s")}");
            (health ?? new ScriptHealthStore(DefaultHealthDirectory)).Remove(stale);
            (fixtures ?? new FixtureStore(DefaultFixtureDirectory)).Remove(stale);
            return stale.Count;
        });
    }

    /// <summary>Merges what the remote has and pushes what it lacks. Does nothing without a remote; a failure is reported in <see cref="LastSyncError"/>. With <see cref="SyncHealth"/> it also shares the health in <see cref="DefaultHealthDirectory"/>.</summary>
    public void Sync() => Sync(null);

    /// <summary>Merges what the remote has and pushes what it lacks. Does nothing without a remote; a failure is reported in <see cref="LastSyncError"/>.</summary>
    /// <param name="health">The health store whose files <see cref="SyncHealth"/> shares, or <see langword="null"/> for the one in <see cref="DefaultHealthDirectory"/>; ignored while <see cref="SyncHealth"/> is off.</param>
    public void Sync(ScriptHealthStore? health)
    {
        if (remote is null)
        {
            return;
        }

        Write(_ => true, SyncHealth ? health ?? new ScriptHealthStore(DefaultHealthDirectory) : null);
    }

    /// <summary>Returns the commits that changed the script for <paramref name="schema"/> on <paramref name="url"/>'s <paramref name="template"/> or its verification, newest first.</summary>
    public IReadOnlyList<ScriptRevision> History(Uri url, JsonElement schema, string? template = null) => History(url, schema, null, template);

    internal IReadOnlyList<ScriptRevision> History(Uri url, JsonElement schema, ScriptInputs? inputs, string? template)
    {
        var name = FileName(url, schema, ScriptTemplate.KeyFor(url, template), ScriptInputSignature.For(inputs));
        lock (_gate)
        {
            if (!Repository.IsValid(Directory))
            {
                return [];
            }

            using var repository = new Repository(Directory);
            return [.. CommitsTouching(repository, name)
                .Select(commit => new ScriptRevision(commit.Sha, commit.Author.When, commit.Message.TrimEnd(), SessionIdOf(commit.Message)))];
        }
    }

    /// <summary>Counts how often the script for <paramref name="schema"/> on <paramref name="url"/>'s <paramref name="template"/> was rewritten since <paramref name="since"/>.</summary>
    public int CountRewrites(Uri url, JsonElement schema, DateTimeOffset since, string? template = null) => CountRewrites(url, schema, null, since, template);

    internal int CountRewrites(Uri url, JsonElement schema, ScriptInputs? inputs, DateTimeOffset since, string? template) =>
        History(url, schema, inputs, template)
            .Count(revision => revision.When >= since && revision.Message.StartsWith(RewriteSubject, StringComparison.Ordinal));

    /// <summary>Counts how often the script for <paramref name="schema"/> on <paramref name="url"/>'s <paramref name="template"/> was rewritten within the last <paramref name="window"/>, measured on the store's clock.</summary>
    public int CountRewrites(Uri url, JsonElement schema, TimeSpan window, string? template = null) =>
        CountRewrites(url, schema, null, _time.GetUtcNow() - window, template);

    internal int CountRewrites(Uri url, JsonElement schema, ScriptInputs? inputs, TimeSpan window, string? template) =>
        CountRewrites(url, schema, inputs, _time.GetUtcNow() - window, template);

    /// <summary>
    /// Gets the folder agent session transcripts go to by default: a <c>sessions</c> folder next to the repository (a store named
    /// <c>scripts</c>) or <c>&lt;name&gt;.sessions</c>, outside it, so recording a session never creates a commit; see <see cref="SessionLog"/>.
    /// </summary>
    public string DefaultSessionDirectory => Sibling("sessions", ".sessions");

    /// <summary>Gets the folder holding this store's health files by default: next to the script repository and outside it, so recording health never dirties or commits to the scripts.</summary>
    public string DefaultHealthDirectory => Sibling("health", ".health");

    private string Sibling(string folder, string suffix)
    {
        var store = Path.TrimEndingDirectorySeparator(Directory);
        var name = Path.GetFileName(store);
        return Path.Combine(Path.GetDirectoryName(store) ?? store, name is "scripts" ? folder : $"{name}{suffix}");
    }

    internal static string? SessionIdOf(string message)
    {
        var match = SessionTrailerLine().Match(message);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>Gets the folder holding this store's fixtures by default: next to the script repository and outside it, so capturing a page never dirties or commits to the scripts.</summary>
    public string DefaultFixtureDirectory
    {
        get
        {
            var store = Path.TrimEndingDirectorySeparator(Directory);
            var name = Path.GetFileName(store);
            return Path.Combine(Path.GetDirectoryName(store) ?? store, name is "scripts" ? "fixtures" : $"{name}.fixtures");
        }
    }

    internal string ScriptPath(Uri url, JsonElement schema, string? template = null) => ScriptPath(url, schema, null, template);

    internal string ScriptPath(Uri url, JsonElement schema, ScriptInputs? inputs, string? template) =>
        Path.Combine(Directory, FileName(url, schema, ScriptTemplate.KeyFor(url, template), ScriptInputSignature.For(inputs)));

    internal static string FileName(Uri url, JsonElement schema, string? templateKey = null, string? inputSignature = null)
    {
        var identity = templateKey is null ? url.AbsoluteUri : $"template:{templateKey}";
        var key = $"{identity}\n{JsonSerializer.Serialize(schema)}";
        if (inputSignature is not null)
        {
            key += $"\ninputs:{inputSignature}";
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..12];
        var name = UnsafeChars().Replace(templateKey ?? $"{url.Host}{url.AbsolutePath}", "-").Trim('-');
        return $"{(name.Length > 60 ? name[..60] : name)}-{hash}.csx";
    }

    private bool NeedsVerification(string name, Uri url)
    {
        lock (_gate)
        {
            try
            {
                if (!Repository.IsValid(Directory))
                {
                    return false;
                }

                using var repository = new Repository(Directory);
                return ReadMetadata(repository, name) is { } metadata && NeedsVerification(metadata, url);
            }
            catch (LibGit2SharpException)
            {
                return false;
            }
        }
    }

    private bool NeedsVerification(ScriptMetadata metadata, Uri url) =>
        !(metadata.VerifiedUrls ?? []).Contains(url.AbsoluteUri, StringComparer.Ordinal)
        || _time.GetUtcNow() - (metadata.VerifiedAt ?? metadata.AuthoredAt) >= VerificationRefresh;

    // Opens the repository for a write while holding the in-process and the cross-process lock, after bringing it up to
    // date with the remote, and pushes the result.
    private T Write<T>(Func<Repository, T> action, ScriptHealthStore? shareHealth = null)
    {
        lock (_gate)
        {
            Initialize();
            LastSyncError = null;
            using var fileLock = AcquireFileLock();
            using var repository = new Repository(Directory);
            if (remote is not null)
            {
                Pull(repository);
            }

            var result = action(repository);
            if (remote is not null)
            {
                Push(repository);
                if (shareHealth is not null)
                {
                    SyncHealthBranch(repository, shareHealth);
                }
            }

            return result;
        }
    }

    // Two writers may initialize at once, before there is a lock file to wait on; the loser sees a locked config.
    private void Initialize()
    {
        for (var attempt = 1; !Repository.IsValid(Directory); attempt++)
        {
            try
            {
                System.IO.Directory.CreateDirectory(Directory);
                Repository.Init(Directory);
            }
            catch (LibGit2SharpException) when (attempt < 20)
            {
                Thread.Sleep(50);
            }
        }
    }

    // The lock lives in .git so it never shows up as an untracked file in the working tree.
    private FileStream AcquireFileLock()
    {
        var path = Path.Combine(Directory, ".git", "sanare.lock");
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (waited.Elapsed < LockTimeout)
            {
                Thread.Sleep(25);
            }
        }
    }

    private void Pull(Repository repository)
    {
        try
        {
            EnsureRemote(repository);
            var origin = repository.Network.Remotes[RemoteName];
            Commands.Fetch(repository, RemoteName, origin.FetchRefSpecs.Select(spec => spec.Specification), new FetchOptions(), null);

            var tip = repository.Branches[$"{RemoteName}/{repository.Head.FriendlyName}"]?.Tip;
            if (tip is null)
            {
                return;
            }

            if (repository.Head.Tip is null)
            {
                repository.Refs.Add(repository.Head.CanonicalName, tip.Id);
                repository.Reset(ResetMode.Hard, tip);
            }
            else if (repository.Merge(tip, Signature(), new MergeOptions { FileConflictStrategy = CheckoutFileConflictStrategy.Ours }).Status == MergeStatus.Conflicts)
            {
                repository.Reset(ResetMode.Hard, repository.Head.Tip);
                LastSyncError = "The remote could not be merged; the local scripts were kept.";
            }
        }
        catch (LibGit2SharpException exception)
        {
            LastSyncError = exception.Message;
        }
    }

    private void Push(Repository repository)
    {
        if (repository.Head.Tip is null)
        {
            return;
        }

        try
        {
            EnsureRemote(repository);
            // Push does not throw when the server rejects a ref, for example a non-fast-forward; it only reports it here.
            var options = new PushOptions { OnPushStatusError = error => LastSyncError = error.Message };
            repository.Network.Push(repository.Network.Remotes[RemoteName], repository.Head.CanonicalName, options);
        }
        catch (LibGit2SharpException exception)
        {
            LastSyncError = exception.Message;
        }
    }

    private void EnsureRemote(Repository repository)
    {
        var existing = repository.Network.Remotes[RemoteName];
        if (existing is null)
        {
            repository.Network.Remotes.Add(RemoteName, remote);
        }
        else if (existing.Url != remote)
        {
            repository.Network.Remotes.Update(RemoteName, updater => updater.Url = remote);
        }
    }

    private Signature Signature() =>
        // A fixed identity keeps commits working on machines without a git user configured, and marks them as generated.
        new("Sanare", "sanare@localhost", _time.GetUtcNow());

    private Commit Commit(Repository repository, IEnumerable<string> paths, string message)
    {
        var stagedPaths = paths.ToArray();
        var signature = Signature();

        // An external git process can briefly hold the index lock even though writers of this store are serialized.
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

    private StoredScript ToStoredScript(string name, string script, ScriptMetadata metadata, string commit) =>
        new(
            Path.Combine(Directory, name),
            script,
            metadata.AuthoredAt,
            commit,
            metadata.VerifiedUrls ?? [],
            metadata.VerifiedAt);

    private void WriteMetadata(string scriptName, ScriptMetadata metadata) =>
        File.WriteAllText(Path.Combine(Directory, MetadataName(scriptName)), JsonSerializer.Serialize(metadata, MetadataOptions));

    private static ScriptMetadata? ReadMetadata(Repository repository, string scriptName) =>
        repository.Head.Tip?[MetadataName(scriptName)]?.Target is Blob blob ? TryDeserialize(blob) : null;

    private static IEnumerable<(string ScriptName, ScriptMetadata Metadata)> ReadMetadata(Repository repository)
    {
        foreach (var entry in repository.Head.Tip?.Tree ?? Enumerable.Empty<TreeEntry>())
        {
            if (entry.Name.EndsWith(".json", StringComparison.Ordinal)
                && entry.Target is Blob blob
                && TryDeserialize(blob) is { } metadata)
            {
                yield return (Path.ChangeExtension(entry.Name, ".csx"), metadata);
            }
        }
    }

    private static StoredScriptInfo ToInfo(string scriptName, ScriptMetadata metadata) =>
        new(
            scriptName,
            metadata.Template ?? metadata.Url,
            metadata.Template,
            Uri.TryCreate(metadata.Url, UriKind.Absolute, out var page) && page.Host.Length > 0 ? page.Host : StoredScriptInfo.UnknownHost,
            metadata.AuthoredAt,
            metadata.VerifiedAt);

    private static ScriptMetadata? TryDeserialize(Blob blob)
    {
        try
        {
            return JsonSerializer.Deserialize<ScriptMetadata>(blob.GetContentText(), MetadataOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Called under _gate. The history walk is cached per head, because Find runs on every extraction.
    private string AuthoringCommit(Repository repository, Commit head, string name)
    {
        if (_authoringCommitsHead != head.Sha)
        {
            _authoringCommits.Clear();
            _authoringCommitsHead = head.Sha;
        }

        if (!_authoringCommits.TryGetValue(name, out var sha))
        {
            sha = LastCommitTouching(repository, name)?.Sha ?? head.Sha;
            _authoringCommits[name] = sha;
        }

        return sha;
    }

    // The script file itself, not its metadata, so a verification commit does not count as a new version. QueryBy is
    // not used because LibGit2Sharp's file history throws on some histories.
    private static Commit? LastCommitTouching(Repository repository, string name) =>
        repository.Commits.FirstOrDefault(commit => commit.Parents.Count() < 2
            && commit[name]?.Target.Sha != commit.Parents.FirstOrDefault()?[name]?.Target.Sha);

    // Compares each commit with its first parent (merge commits from a sync carry no change of their own).
    // QueryBy follows a path's history only while it exists, so it misses the commit that deletes it.
    private static IEnumerable<Commit> CommitsTouching(Repository repository, string name)
    {
        var metadataName = MetadataName(name);
        return repository.Commits.Where(commit =>
        {
            var parent = commit.Parents.FirstOrDefault();
            return commit.Parents.Count() < 2
                && (commit[name]?.Target.Sha != parent?[name]?.Target.Sha
                    || commit[metadataName]?.Target.Sha != parent?[metadataName]?.Target.Sha);
        });
    }

    private static string MetadataName(string scriptName) => Path.ChangeExtension(scriptName, ".json");

    [GeneratedRegex(@"^Sanare-Session:[ \t]*(\S+)[ \t]*$", RegexOptions.Multiline | RegexOptions.RightToLeft)]
    private static partial Regex SessionTrailerLine();

    [GeneratedRegex("[^A-Za-z0-9]+")]
    private static partial Regex UnsafeChars();

    private sealed record ScriptMetadata(
        string Url,
        JsonElement Schema,
        DateTimeOffset AuthoredAt,
        string? Template = null,
        IReadOnlyList<string>? VerifiedUrls = null,
        DateTimeOffset? VerifiedAt = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? InputSchema = null);
}

/// <summary>A script kept in a <see cref="ScriptStore"/>.</summary>
/// <param name="Path">The script file in the repository's working tree.</param>
/// <param name="Script">The committed script source.</param>
/// <param name="AuthoredAt">When the agent wrote it; <see cref="ScriptStore.Prune(TimeSpan, ScriptHealthStore)"/> falls back to it for a script never verified since.</param>
/// <param name="Commit">The id of the commit that last changed the script.</param>
/// <param name="VerifiedUrls">The pages it was seen working on, oldest first, at most 20.</param>
/// <param name="VerifiedAt">When it was last seen working.</param>
public sealed record StoredScript(
    string Path,
    string Script,
    DateTimeOffset AuthoredAt,
    string Commit,
    IReadOnlyList<string> VerifiedUrls,
    DateTimeOffset? VerifiedAt);

/// <summary>A script in a <see cref="ScriptStore"/>, described without its source.</summary>
/// <param name="File">The script's file name in the store, which names its health file too.</param>
/// <param name="Key">The template the script runs on, or the page URL of a script that belongs to one page.</param>
/// <param name="Template">The template, or <see langword="null"/> for a script of one exact URL.</param>
/// <param name="Host">The host of the page the script was authored on.</param>
/// <param name="AuthoredAt">When the agent wrote it.</param>
/// <param name="VerifiedAt">When it was last seen working, or <see langword="null"/> if it never was since it was written.</param>
public sealed record StoredScriptInfo(
    string File,
    string Key,
    string? Template,
    string Host,
    DateTimeOffset AuthoredAt,
    DateTimeOffset? VerifiedAt)
{
    /// <summary>The host reported when a script's page URL cannot be read.</summary>
    public const string UnknownHost = "(unknown host)";
}

/// <summary>One commit in a script's history.</summary>
/// <param name="Commit">The commit id.</param>
/// <param name="When">When it was committed.</param>
/// <param name="Message">The commit message.</param>
/// <param name="SessionId">The id of the agent session that wrote this revision, from its <c>Sanare-Session</c> trailer; <see langword="null"/> for a commit without one, such as a verification.</param>
public sealed record ScriptRevision(string Commit, DateTimeOffset When, string Message, string? SessionId = null);
