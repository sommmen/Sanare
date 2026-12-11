using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Sanare.Core.Scripting;

/// <summary>
/// Keeps captured pages of a script on disk so the script can be run on them without a network. A page is trimmed to what a
/// script selects on (no scripts, styles, svg, comments, data: URIs, or style, <c>on*</c> and <c>data-*</c> attributes except
/// <c>data-test*</c>), cut at <see cref="FixtureOptions.MaxTrimmedBytes"/>, gzipped, and stored as
/// <c>&lt;script-file&gt;/&lt;contentHash&gt;.html.gz</c> with a <c>&lt;contentHash&gt;.json</c> describing it. Capturing a page that
/// trims to a page already kept updates that fixture instead of adding another.
/// </summary>
/// <remarks>
/// <para>
/// The folder sits beside the script repository and outside it, like <see cref="ScriptHealthStore"/>, so capturing never dirties
/// or commits to the scripts. <see cref="ScriptStore.Prune(TimeSpan, ScriptHealthStore)"/> and <see cref="ScriptStore.Delete(Uri, System.Text.Json.JsonElement, string)"/> remove the fixtures of the
/// scripts they remove. The limits are in <see cref="FixtureOptions"/>.
/// </para>
/// <para>Writes are safe across threads, store instances and processes on the same folder.</para>
/// </remarks>
/// <param name="directory">The folder holding one subfolder of fixtures per script, created on the first capture; <see cref="DefaultDirectory"/> next to the default script store.</param>
/// <param name="options">The size and count limits, or <see langword="null"/> for the defaults.</param>
/// <param name="timeProvider">The clock that dates captures, or <see langword="null"/> for the system clock.</param>
public sealed class FixtureStore(string directory, FixtureOptions? options = null, TimeProvider? timeProvider = null)
{
    /// <summary>The default folder, relative to the working directory.</summary>
    public const string DefaultDirectory = ".sanare/fixtures";

    private const string HtmlSuffix = ".html.gz";
    private const string MetadataSuffix = ".json";
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions MetadataOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly Lock _gate = new();
    private readonly FixtureOptions _options = Validated(options);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>Gets the folder holding the fixtures.</summary>
    public string Directory { get; } = Path.GetFullPath(directory);

    /// <summary>Gets the limits this store enforces.</summary>
    public FixtureOptions Options => _options;

    /// <summary>
    /// Trims and stores a captured page of a script, then evicts fixtures beyond the limits. A page whose trimmed form is already
    /// kept refreshes that fixture's URL and time, and its baseline when one is given.
    /// </summary>
    /// <param name="scriptFile">The script's file name in its <see cref="ScriptStore"/>, such as <c>shop.example-products-1a2b3c4d5e6f.csx</c>.</param>
    /// <param name="url">The page that was captured.</param>
    /// <param name="html">The page's DOM, for example after the script's last navigation settled.</param>
    /// <param name="baseline">The JSON the working script returned on this page, or <see langword="null"/> when no accepted script has run on it, for example because the page is broken.</param>
    /// <returns>The stored fixture.</returns>
    public Fixture Capture(string scriptFile, Uri url, string html, string? baseline = null)
    {
        ValidateScriptFile(scriptFile);
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(html);

        var trimmed = FixtureHtml.Truncate(FixtureHtml.Trim(html), _options.MaxTrimmedBytes, out var truncated);
        var bytes = Encoding.UTF8.GetBytes(trimmed);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes))[..24];
        var folder = ScriptFolder(scriptFile);

        lock (_gate)
        {
            System.IO.Directory.CreateDirectory(Directory);
            using var fileLock = AcquireFileLock();
            System.IO.Directory.CreateDirectory(folder);

            var htmlPath = Path.Combine(folder, hash + HtmlSuffix);
            if (!File.Exists(htmlPath))
            {
                WriteAtomically(htmlPath, Compress(bytes));
            }

            var existing = ReadMetadata(Path.Combine(folder, hash + MetadataSuffix));
            var metadata = new FixtureMetadata(url.ToString(), _time.GetUtcNow(), truncated, bytes.Length, baseline ?? existing?.Baseline);
            WriteAtomically(Path.Combine(folder, hash + MetadataSuffix), JsonSerializer.SerializeToUtf8Bytes(metadata, MetadataOptions));

            Enforce(scriptFile, hash);
            return Load(scriptFile).FirstOrDefault(fixture => fixture.ContentHash == hash)
                ?? ToFixture(scriptFile, hash, metadata, pinned: false);
        }
    }

    /// <summary>Records the JSON the working script returned on a stored fixture, which makes it the script's baseline fixture if it is the newest with one.</summary>
    /// <param name="scriptFile">The script's file name in its <see cref="ScriptStore"/>.</param>
    /// <param name="contentHash">The <see cref="Fixture.ContentHash"/> of the fixture.</param>
    /// <param name="baseline">The JSON the script returned.</param>
    /// <returns>The updated fixture, or <see langword="null"/> when there is no such fixture.</returns>
    public Fixture? SetBaseline(string scriptFile, string contentHash, string baseline)
    {
        ValidateScriptFile(scriptFile);
        ValidateHash(contentHash);
        ArgumentNullException.ThrowIfNull(baseline);

        lock (_gate)
        {
            var path = Path.Combine(ScriptFolder(scriptFile), contentHash + MetadataSuffix);
            if (!System.IO.Directory.Exists(Directory))
            {
                return null;
            }

            using var fileLock = AcquireFileLock();
            if (ReadMetadata(path) is not { } metadata || !File.Exists(Path.Combine(ScriptFolder(scriptFile), contentHash + HtmlSuffix)))
            {
                return null;
            }

            WriteAtomically(path, JsonSerializer.SerializeToUtf8Bytes(metadata with { Baseline = baseline }, MetadataOptions));
            return Load(scriptFile).FirstOrDefault(fixture => fixture.ContentHash == contentHash);
        }
    }

    /// <summary>Lists the fixtures kept for a script, newest first.</summary>
    /// <param name="scriptFile">The script's file name in its <see cref="ScriptStore"/>.</param>
    public IReadOnlyList<Fixture> List(string scriptFile)
    {
        ValidateScriptFile(scriptFile);
        lock (_gate)
        {
            return System.IO.Directory.Exists(ScriptFolder(scriptFile)) ? Load(scriptFile) : [];
        }
    }

    /// <summary>Returns the trimmed page of a fixture.</summary>
    /// <param name="scriptFile">The script's file name in its <see cref="ScriptStore"/>.</param>
    /// <param name="contentHash">The <see cref="Fixture.ContentHash"/> of the fixture.</param>
    /// <returns>The HTML, or <see langword="null"/> when there is no such fixture or its file is unreadable.</returns>
    public string? ReadHtml(string scriptFile, string contentHash)
    {
        ValidateScriptFile(scriptFile);
        ValidateHash(contentHash);

        var path = Path.Combine(ScriptFolder(scriptFile), contentHash + HtmlSuffix);
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var reader = new StreamReader(gzip, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Deletes every fixture of a script. A file that cannot be deleted stays.</summary>
    /// <param name="scriptFile">The script's file name in its <see cref="ScriptStore"/>.</param>
    public void Remove(string scriptFile)
    {
        ValidateScriptFile(scriptFile);
        Remove([scriptFile]);
    }

    /// <summary>Deletes the fixtures of scripts that no longer exist, so they do not outlive them. A file that cannot be deleted stays.</summary>
    /// <param name="scriptFiles">The scripts' file names in their <see cref="ScriptStore"/>.</param>
    internal void Remove(IEnumerable<string> scriptFiles)
    {
        lock (_gate)
        {
            if (!System.IO.Directory.Exists(Directory))
            {
                return;
            }

            try
            {
                using var fileLock = AcquireFileLock();
                foreach (var scriptFile in scriptFiles)
                {
                    ValidateScriptFile(scriptFile);
                    var folder = ScriptFolder(scriptFile);
                    if (System.IO.Directory.Exists(folder))
                    {
                        System.IO.Directory.Delete(folder, recursive: true);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static FixtureOptions Validated(FixtureOptions? options)
    {
        options ??= new FixtureOptions();
        options.Validate();
        return options;
    }

    private static void ValidateScriptFile(string scriptFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scriptFile);
        if (Path.GetFileName(scriptFile) != scriptFile || scriptFile.TrimEnd('.', ' ').Length == 0)
        {
            throw new ArgumentException("A script file is a file name, not a path.", nameof(scriptFile));
        }
    }

    private static void ValidateHash(string contentHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        if (!contentHash.All(char.IsAsciiHexDigit))
        {
            throw new ArgumentException("A content hash is hexadecimal.", nameof(contentHash));
        }
    }

    private static byte[] Compress(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize))
        {
            gzip.Write(bytes);
        }

        return output.ToArray();
    }

    private static void WriteAtomically(string path, byte[] content)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(temporary, content);
        File.Move(temporary, path, overwrite: true);
    }

    private static FixtureMetadata? ReadMetadata(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<FixtureMetadata>(File.ReadAllBytes(path), MetadataOptions) : null;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Fixture ToFixture(string scriptFile, string hash, FixtureMetadata metadata, bool pinned) =>
        new(scriptFile, hash, new Uri(metadata.Url, UriKind.RelativeOrAbsolute), metadata.CapturedAt, metadata.Truncated, metadata.TrimmedBytes, metadata.Baseline, pinned);

    private string ScriptFolder(string scriptFile) => Path.Combine(Directory, scriptFile);

    // Newest first. A fixture counts only when both its files are there and its metadata reads.
    private List<Fixture> Load(string scriptFile)
    {
        var folder = ScriptFolder(scriptFile);
        var entries = new List<(string Hash, FixtureMetadata Metadata)>();
        foreach (var path in System.IO.Directory.EnumerateFiles(folder, "*" + MetadataSuffix))
        {
            var hash = Path.GetFileNameWithoutExtension(path);
            if (File.Exists(Path.Combine(folder, hash + HtmlSuffix)) && ReadMetadata(path) is { } metadata)
            {
                entries.Add((hash, metadata));
            }
        }

        entries.Sort((left, right) => right.Metadata.CapturedAt != left.Metadata.CapturedAt
            ? right.Metadata.CapturedAt.CompareTo(left.Metadata.CapturedAt)
            : string.CompareOrdinal(left.Hash, right.Hash));

        var pinned = entries.FirstOrDefault(entry => entry.Metadata.Baseline is not null).Hash;
        return [.. entries.Select(entry => ToFixture(scriptFile, entry.Hash, entry.Metadata, pinned is not null && entry.Hash == pinned))];
    }

    private void Enforce(string scriptFile, string justCaptured)
    {
        var folder = ScriptFolder(scriptFile);
        var fixtures = Load(scriptFile);
        var pinned = fixtures.Where(fixture => fixture.Pinned).Select(fixture => fixture.ContentHash).ToHashSet(StringComparer.Ordinal);
        var places = _options.MaxPerScript - pinned.Count;

        // The fixture just captured keeps its place even when older ones would outrank it by clock skew.
        var kept = fixtures
            .Where(fixture => !fixture.Pinned)
            .OrderByDescending(fixture => fixture.ContentHash == justCaptured)
            .ThenByDescending(fixture => fixture.CapturedAt)
            .Take(places)
            .Select(fixture => fixture.ContentHash)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var fixture in fixtures.Where(fixture => !fixture.Pinned && !kept.Contains(fixture.ContentHash)))
        {
            DeleteFixture(folder, fixture.ContentHash);
        }

        DeleteOrphans(folder);
        EvictBeyondTotal(scriptFile, justCaptured);
    }

    private void EvictBeyondTotal(string scriptFile, string justCaptured)
    {
        var all = new List<(string Script, Fixture Fixture, long Bytes)>();
        long total = 0;
        foreach (var folder in System.IO.Directory.EnumerateDirectories(Directory))
        {
            var name = Path.GetFileName(folder);
            total += System.IO.Directory.EnumerateFiles(folder).Sum(path => new FileInfo(path).Length);
            foreach (var fixture in Load(name))
            {
                var bytes = SizeOf(folder, fixture.ContentHash);
                all.Add((name, fixture, bytes));
            }
        }

        foreach (var (script, fixture, bytes) in all
            .Where(entry => !entry.Fixture.Pinned && !(entry.Script == scriptFile && entry.Fixture.ContentHash == justCaptured))
            .OrderBy(entry => entry.Fixture.CapturedAt)
            .ThenBy(entry => entry.Script, StringComparer.Ordinal)
            .ThenBy(entry => entry.Fixture.ContentHash, StringComparer.Ordinal))
        {
            if (total <= _options.MaxTotalBytes)
            {
                break;
            }

            DeleteFixture(ScriptFolder(script), fixture.ContentHash);
            total -= bytes;
        }
    }

    private static long SizeOf(string folder, string hash) =>
        new FileInfo(Path.Combine(folder, hash + HtmlSuffix)).Length + new FileInfo(Path.Combine(folder, hash + MetadataSuffix)).Length;

    private static void DeleteFixture(string folder, string hash)
    {
        // The metadata goes first: a fixture without it no longer counts, so a crash in between leaves only an orphan.
        File.Delete(Path.Combine(folder, hash + MetadataSuffix));
        File.Delete(Path.Combine(folder, hash + HtmlSuffix));
    }

    // Removes what Load ignores: a page without readable metadata, metadata without a page, and leftover temporary files.
    private static void DeleteOrphans(string folder)
    {
        foreach (var path in System.IO.Directory.EnumerateFiles(folder, "*" + HtmlSuffix))
        {
            var hash = Path.GetFileName(path)[..^HtmlSuffix.Length];
            if (!File.Exists(Path.Combine(folder, hash + MetadataSuffix)))
            {
                File.Delete(path);
            }
        }

        foreach (var path in System.IO.Directory.EnumerateFiles(folder, "*" + MetadataSuffix).Where(path => ReadMetadata(path) is null))
        {
            DeleteFixture(folder, Path.GetFileNameWithoutExtension(path));
        }

        foreach (var path in System.IO.Directory.EnumerateFiles(folder, "*.tmp"))
        {
            File.Delete(path);
        }
    }

    private FileStream AcquireFileLock()
    {
        var path = Path.Combine(Directory, ".lock");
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

    private sealed record FixtureMetadata(string Url, DateTimeOffset CapturedAt, bool Truncated, int TrimmedBytes, string? Baseline);
}
