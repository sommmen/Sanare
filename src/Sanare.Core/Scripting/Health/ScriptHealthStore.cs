using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sanare.Core.Extraction;

namespace Sanare.Core.Scripting;

/// <summary>
/// Keeps, per script, how often each field of its extractions is filled and valid over time, and judges from that whether
/// the script is decaying silently: still returning data, but less of it or worse.
/// </summary>
/// <remarks>
/// One <c>&lt;script-file&gt;.health.json</c> per script lives in <paramref name="directory"/>, outside the script git
/// repository, so a run makes no commit. Writes are atomic and serialised across threads and processes; a corrupt file
/// resets that script's history instead of failing. Each extraction adds one entry per field, the share of the field's
/// values that are filled and the share that are valid, to a rolling window of <see cref="ExtractionHealthOptions.WindowSize"/>;
/// the first <see cref="ExtractionHealthOptions.MinSamples"/> entries fix the field's baseline, and a later rewrite of the script does not reset it.
/// </remarks>
/// <param name="directory">The folder holding the health files, created on the first write; <see cref="DefaultDirectory"/> next to the default script store.</param>
/// <param name="options">When a drop counts as decay, or <see langword="null"/> for the defaults.</param>
/// <param name="timeProvider">The clock that dates the start of a decay, or <see langword="null"/> for the system clock.</param>
public sealed class ScriptHealthStore(string directory, ExtractionHealthOptions? options = null, TimeProvider? timeProvider = null)
{
    /// <summary>The default folder, relative to the working directory.</summary>
    public const string DefaultDirectory = ".sanare/health";

    private const int FileVersion = 1;
    private const int MaxFingerprints = 5;
    private const int MaxReferenceUrls = 3;
    private const double Tolerance = 1e-9;
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions FileOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly Lock _gate = new();
    private readonly ExtractionHealthOptions _options = Validated(options);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    internal QualityRules Rules => _options.Rules;

    /// <summary>Gets the folder holding the health files.</summary>
    public string Directory { get; } = Path.GetFullPath(directory);

    /// <summary>Gets the health file of the script stored as <paramref name="scriptFile"/>.</summary>
    /// <param name="scriptFile">The script's file name in its <see cref="ScriptStore"/>, such as <c>shop.example-products-1a2b3c4d5e6f.csx</c>.</param>
    public string PathFor(string scriptFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scriptFile);
        if (Path.GetFileName(scriptFile) != scriptFile)
        {
            throw new ArgumentException("A script file is a file name, not a path.", nameof(scriptFile));
        }

        return Path.Combine(Directory, $"{scriptFile}.health.json");
    }

    /// <summary>Returns the health of a script as last recorded, without recording anything.</summary>
    /// <param name="scriptFile">The script's file name in its <see cref="ScriptStore"/>.</param>
    /// <returns>The recorded health, or <see cref="ScriptHealth.Healthy"/> when nothing was recorded or the file is corrupt.</returns>
    public ScriptHealth Get(string scriptFile)
    {
        var path = PathFor(scriptFile);
        lock (_gate)
        {
            if (!System.IO.Directory.Exists(Directory))
            {
                return ScriptHealth.Healthy;
            }

            using var fileLock = AcquireFileLock();
            return Evaluate(Load(path));
        }
    }

    /// <summary>Adds one extraction's per-field observations to a script's history and returns its health afterwards.</summary>
    /// <param name="scriptFile">The script's file name in its <see cref="ScriptStore"/>.</param>
    /// <param name="quality">What the extraction filled and which values broke their schema keywords.</param>
    /// <param name="url">The page that was extracted; kept as a reference for fields that were filled and valid on it.</param>
    /// <returns>The script's health including this extraction; an extraction that observed no field changes nothing.</returns>
    public ScriptHealth Record(string scriptFile, ExtractionQuality quality, Uri? url = null)
    {
        ArgumentNullException.ThrowIfNull(quality);
        var path = PathFor(scriptFile);
        lock (_gate)
        {
            System.IO.Directory.CreateDirectory(Directory);
            using var fileLock = AcquireFileLock();
            var file = Load(path);
            if (quality.Fields.Count == 0)
            {
                return Evaluate(file);
            }

            Apply(file, quality, url);
            file.Observations++;
            var health = Evaluate(file);
            file.DecayedSince = health.Status == ScriptHealthStatus.Decayed ? file.DecayedSince ?? _time.GetUtcNow() : null;
            Save(path, file);
            return health with { DecayedSince = file.DecayedSince };
        }
    }

    /// <summary>Returns the health recorded for a script, or <see langword="null"/> when nothing has been recorded for it yet, which includes an unreadable file.</summary>
    /// <param name="scriptFile">The script's file name in its <see cref="ScriptStore"/>.</param>
    public ScriptHealth? Find(string scriptFile) => Find(scriptFile, []);

    private ScriptHealth? Find(string scriptFile, IReadOnlyList<string> peerFiles)
    {
        var path = PathFor(scriptFile);
        lock (_gate)
        {
            try
            {
                var peers = peerFiles.Select(Parse).Where(HasData).ToList();
                HealthFile file;
                if (System.IO.Directory.Exists(Directory))
                {
                    using var fileLock = AcquireFileLock();
                    file = Load(path);
                }
                else
                {
                    file = new HealthFile();
                }

                file = Merged(file, peers);
                return HasData(file) ? Evaluate(file) : null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    private static bool HasData(HealthFile file) => file.Observations > 0 || file.Paths.Count > 0 || file.RejectedReason is not null;

    // This machine's file stays the source of truth for its own state; the other machines add their recent observations to the window.
    private HealthFile Merged(HealthFile own, List<HealthFile> peers)
    {
        if (peers.Count == 0)
        {
            return own;
        }

        var merged = new HealthFile
        {
            Observations = own.Observations + peers.Sum(peer => peer.Observations),
            DecayedSince = own.DecayedSince,
            RejectedReason = own.RejectedReason,
        };
        var paths = own.Paths.Keys.Concat(peers.SelectMany(peer => peer.Paths.Keys)).Distinct(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var states = new List<PathState>();
            if (own.Paths.TryGetValue(path, out var ownState))
            {
                states.Add(ownState);
            }

            states.AddRange(peers.Select(peer => peer.Paths.GetValueOrDefault(path)).OfType<PathState>());
            merged.Paths[path] = Union(states);
        }

        return merged;
    }

    // Observations are de-duplicated by timestamp and page; a state recorded before stamps existed keeps its values as the oldest.
    private PathState Union(List<PathState> states)
    {
        var window = UnionObservations(states).OrderBy(entry => entry.At).TakeLast(_options.WindowSize).ToList();
        return new PathState
        {
            Seen = states.Sum(state => state.Seen),
            Fill = [.. window.Select(entry => entry.Fill)],
            Valid = [.. window.Select(entry => entry.Valid)],
            Stamps = [.. window.Select(entry => new Stamp { At = entry.At, Page = entry.Page })],
            BaselineFill = states.Select(state => state.BaselineFill).FirstOrDefault(value => value is not null),
            BaselineValid = states.Select(state => state.BaselineValid).FirstOrDefault(value => value is not null),
            BaselineVariety = states.Select(state => state.BaselineVariety).FirstOrDefault(value => value is not null),
            Fingerprints = [.. states.SelectMany(state => state.Fingerprints).Distinct(StringComparer.Ordinal).TakeLast(MaxFingerprints)],
            ReferenceUrls = [.. states.SelectMany(state => state.ReferenceUrls).Distinct(StringComparer.Ordinal).TakeLast(MaxReferenceUrls)],
            Pages = [.. UnionPages(states).TakeLast(_options.WindowSize)],
        };
    }

    private static List<Observation> UnionObservations(List<PathState> states)
    {
        var entries = new List<Observation>();
        var seen = new HashSet<(DateTimeOffset At, string? Page)>();
        foreach (var state in states.Where(state => state.Valid.Count > 0))
        {
            var stamped = state.Stamps.Count == state.Fill.Count && state.Valid.Count == state.Fill.Count;
            for (var i = 0; i < state.Fill.Count; i++)
            {
                var stamp = stamped ? state.Stamps[i] : new Stamp { At = DateTimeOffset.MinValue };
                if (stamp.At == DateTimeOffset.MinValue || seen.Add((stamp.At, stamp.Page)))
                {
                    entries.Add(new Observation(stamp.At, stamp.Page, state.Fill[i], state.Valid[Math.Min(i, state.Valid.Count - 1)]));
                }
            }
        }

        return entries;
    }

    private static List<PageValue> UnionPages(List<PathState> states)
    {
        var pages = new List<PageValue>();
        foreach (var page in states.SelectMany(state => state.Pages).OrderBy(page => page.At ?? DateTimeOffset.MinValue))
        {
            pages.RemoveAll(existing => existing.Page == page.Page);
            pages.Add(page);
        }

        return pages;
    }

    private readonly record struct Observation(DateTimeOffset At, string? Page, double Fill, double Valid);

    /// <summary>Joins the scripts of <paramref name="store"/> with their recorded health, grouped by host.</summary>
    /// <remarks>
    /// A script nothing was recorded for is listed without health rather than reported healthy. Reading never fails on a missing, locked or corrupt health file.
    /// With <see cref="ScriptStore.SyncHealth"/>, the health the other machines shared at the last <see cref="ScriptStore.Sync()"/> is unioned with this machine's own.
    /// </remarks>
    /// <param name="store">The script store to report on.</param>
    public ScriptHealthReport GetReport(ScriptStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var peers = store.ReadPeerHealth();
        var hosts = store.List()
            .GroupBy(script => script.Host, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new HostHealthReport(
                group.Key,
                [.. group
                    .Select(script => new ScriptHealthEntry(script, Find(script.File, peers.GetValueOrDefault(script.File) ?? [])))
                    .OrderByDescending(entry => entry.Status ?? ScriptHealthStatus.Healthy)
                    .ThenBy(entry => entry.Health is null ? 1 : 0)
                    .ThenBy(entry => entry.Script.Key, StringComparer.Ordinal)
                    .ThenBy(entry => entry.Script.File, StringComparer.Ordinal)]));
        return new ScriptHealthReport([.. hosts]);
    }

    /// <summary>Deletes the health files of scripts that no longer exist, so their history does not outlive them. A file that cannot be deleted stays.</summary>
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
                    File.Delete(PathFor(scriptFile));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    internal TimeProvider Clock => _time;

    /// <summary>Marks a script as <see cref="ScriptHealthStatus.Decayed"/> because its consumer rejected its data, until the script is rewritten.</summary>
    /// <remarks>Reporting again before a rewrite replaces the reason and keeps <see cref="ScriptHealth.DecayedSince"/>, so it is safe to repeat.</remarks>
    /// <param name="scriptFile">The script's file name in its <see cref="ScriptStore"/>.</param>
    /// <param name="reason">Why the consumer rejected the data.</param>
    /// <returns>The script's health including the rejection.</returns>
    internal ScriptHealth Reject(string scriptFile, string reason)
    {
        var path = PathFor(scriptFile);
        lock (_gate)
        {
            System.IO.Directory.CreateDirectory(Directory);
            using var fileLock = AcquireFileLock();
            var file = Load(path);
            file.RejectedReason = reason;
            file.DecayedSince ??= _time.GetUtcNow();
            Save(path, file);
            return Evaluate(file);
        }
    }

    /// <summary>Forgets the recent values of every field of a script that was just rewritten, keeping the baselines, so the new script is judged on its own extractions.</summary>
    /// <remarks>Until a field has <see cref="ExtractionHealthOptions.MinSamples"/> values again it counts as healthy. Does nothing when nothing was recorded for the script.</remarks>
    /// <param name="scriptFile">The script's file name in its <see cref="ScriptStore"/>.</param>
    internal void ResetRecent(string scriptFile)
    {
        var path = PathFor(scriptFile);
        lock (_gate)
        {
            if (!System.IO.Directory.Exists(Directory))
            {
                return;
            }

            using var fileLock = AcquireFileLock();
            if (!File.Exists(path))
            {
                return;
            }

            var file = Load(path);
            foreach (var state in file.Paths.Values)
            {
                state.Fill.Clear();
                state.Valid.Clear();
                state.Stamps.Clear();
                state.Pages.Clear();
                if (state.BaselineFill is null)
                {
                    state.Seen = 0;
                }
            }

            file.DecayedSince = null;
            file.RejectedReason = null;
            Save(path, file);
        }
    }

    private static ExtractionHealthOptions Validated(ExtractionHealthOptions? options)
    {
        var result = options ?? new ExtractionHealthOptions();
        result.Validate();
        return result;
    }

    private void Apply(HealthFile file, ExtractionQuality quality, Uri? url)
    {
        var observed = new HashSet<string>(StringComparer.Ordinal);
        var counted = quality.Fields.Where(field => field.Count > 0).ToList();
        var allPaths = counted.Select(field => field.Path).ToList();
        foreach (var field in counted)
        {
            observed.Add(field.Path);
            var state = StateOf(file, field.Path);
            var reference = field.Filled == field.Count && field.Valid >= field.Count ? url?.AbsoluteUri : null;
            Add(state, (double)field.Filled / field.Count, Math.Min(1d, (double)field.Valid / field.Count), field.Fingerprint, reference, url);
            // A list's own fingerprint hashes only its length, so equal sizes would read as one constant value; its items are judged at their own paths.
            if (field.Filled > 0 && !allPaths.Any(other => other.StartsWith(field.Path + "[]", StringComparison.Ordinal)))
            {
                NotePage(state, url, field);
            }
        }

        // A field the script stopped returning at all is empty; one inside a list that came back empty says nothing.
        foreach (var path in file.Paths.Keys.Where(path => !observed.Contains(path) && InNonEmptyList(path, observed)).ToList())
        {
            Add(file.Paths[path], 0d, 1d, fingerprint: null, reference: null, url);
        }
    }

    private static bool InNonEmptyList(string path, HashSet<string> observed)
    {
        var end = path.LastIndexOf("[]", StringComparison.Ordinal);
        if (end < 0)
        {
            return true;
        }

        var list = path[..(end + 2)];
        return observed.Any(other => other.StartsWith(list, StringComparison.Ordinal));
    }

    private static PathState StateOf(HealthFile file, string path)
    {
        if (!file.Paths.TryGetValue(path, out var state))
        {
            state = new PathState();
            file.Paths.Add(path, state);
        }

        return state;
    }

    private void Add(PathState state, double fill, double valid, string? fingerprint, string? reference, Uri? url)
    {
        state.Seen++;
        while (state.Stamps.Count < state.Fill.Count)
        {
            state.Stamps.Insert(0, new Stamp { At = DateTimeOffset.MinValue });
        }

        Push(state.Fill, fill);
        Push(state.Valid, valid);
        Push(state.Stamps, new Stamp { At = _time.GetUtcNow(), Page = url is null ? null : Hash(url.AbsoluteUri) });
        NoteFingerprint(state, fingerprint);
        NoteReference(state, reference);
        if (state.BaselineFill is null && state.Seen >= _options.MinSamples)
        {
            state.BaselineFill = state.Fill.Average();
            state.BaselineValid = state.Valid.Average();
        }
    }

    private static void NoteFingerprint(PathState state, string? fingerprint)
    {
        if (fingerprint is not null && (state.Fingerprints.Count == 0 || state.Fingerprints[^1] != fingerprint))
        {
            state.Fingerprints.Add(fingerprint);
            Trim(state.Fingerprints, MaxFingerprints);
        }
    }

    private static void NoteReference(PathState state, string? reference)
    {
        if (reference is not null)
        {
            state.ReferenceUrls.Remove(reference);
            state.ReferenceUrls.Add(reference);
            Trim(state.ReferenceUrls, MaxReferenceUrls);
        }
    }

    // Only a hash of the page and one of its value are kept, so long text costs a few bytes and the same page twice counts once.
    private void NotePage(PathState state, Uri? url, FieldObservation field)
    {
        if (url is null)
        {
            return;
        }

        var page = Hash(url.AbsoluteUri);
        state.Pages.RemoveAll(entry => entry.Page == page);
        state.Pages.Add(new PageValue { Page = page, At = _time.GetUtcNow(), Value = $"{field.Fingerprint}.{field.LengthBucket?.ToString(CultureInfo.InvariantCulture) ?? "-"}" });
        Trim(state.Pages, _options.WindowSize);
        if (state.BaselineVariety is null && state.Pages.Count >= _options.MinSamples)
        {
            state.BaselineVariety = (double)state.Pages.Select(entry => entry.Value).Distinct(StringComparer.Ordinal).Count() / state.Pages.Count;
        }
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 6);

    private void Push<T>(List<T> window, T entry)
    {
        window.Add(entry);
        Trim(window, _options.WindowSize);
    }

    private static void Trim<T>(List<T> list, int max)
    {
        if (list.Count > max)
        {
            list.RemoveRange(0, list.Count - max);
        }
    }

    private ScriptHealth Evaluate(HealthFile file)
    {
        var paths = new List<PathHealth>();
        foreach (var (path, state) in file.Paths)
        {
            var fill = state.Fill.Count == 0 ? state.BaselineFill ?? 0d : state.Fill.Average();
            var valid = state.Valid.Count == 0 ? state.BaselineValid ?? 0d : state.Valid.Average();
            var reasons = new List<string>();
            var enough = state.Fill.Count >= _options.MinSamples;
            var fillStatus = enough ? Judge(fill, state.BaselineFill) : ScriptHealthStatus.Healthy;
            var validStatus = enough ? Judge(valid, state.BaselineValid) : ScriptHealthStatus.Healthy;
            var constantPages = ConstantPages(path, state);
            if (fillStatus != ScriptHealthStatus.Healthy)
            {
                reasons.Add(Reason(path, "fill", fill, state.BaselineFill!.Value));
            }

            if (validStatus != ScriptHealthStatus.Healthy)
            {
                reasons.Add(Reason(path, "valid", valid, state.BaselineValid!.Value));
            }

            if (constantPages > 0)
            {
                reasons.Add($"{NameOf(path)} constant across {constantPages.ToString(CultureInfo.InvariantCulture)} pages");
            }

            paths.Add(new PathHealth(
                path,
                (ScriptHealthStatus)Math.Max(Math.Max((int)fillStatus, (int)validStatus), constantPages > 0 ? (int)ScriptHealthStatus.Decayed : 0),
                fill,
                valid,
                state.BaselineFill,
                state.BaselineValid,
                reasons,
                [.. state.ReferenceUrls],
                constantPages));
        }

        var status = paths.Count == 0 ? ScriptHealthStatus.Healthy : paths.Max(path => path.Status);
        var allReasons = paths.SelectMany(path => path.Reasons).ToList();
        if (file.RejectedReason is { } rejected)
        {
            status = ScriptHealthStatus.Decayed;
            allReasons.Insert(0, ScriptHealth.RejectionPrefix + rejected);
        }

        return new ScriptHealth(status, allReasons, paths, file.Observations, status == ScriptHealthStatus.Decayed ? file.DecayedSince : null, file.RejectedReason);
    }

    // The length of the newest run of distinct pages that returned one value, once it is long enough and the path used to vary.
    private int ConstantPages(string path, PathState state)
    {
        if (!_options.DetectConstantValues || state.BaselineVariety is not { } variety || variety < _options.MinBaselineVariety - Tolerance
            || _options.ConstantValueExcludedPaths.Contains(path, StringComparer.Ordinal) || state.Pages.Count == 0)
        {
            return 0;
        }

        var latest = state.Pages[^1].Value;
        var run = 0;
        for (var i = state.Pages.Count - 1; i >= 0 && state.Pages[i].Value == latest; i--)
        {
            run++;
        }

        var needed = Math.Min(_options.MinDistinctPages, _options.WindowSize);
        return needed >= 2 && run >= needed ? run : 0;
    }

    private ScriptHealthStatus Judge(double rate, double? baseline)
    {
        if (baseline is not { } reference || reference < _options.MinBaseline - Tolerance)
        {
            return ScriptHealthStatus.Healthy;
        }

        var drop = reference - rate;
        if (drop >= _options.DropThreshold - Tolerance)
        {
            return ScriptHealthStatus.Decayed;
        }

        return drop >= _options.DegradedThreshold - Tolerance ? ScriptHealthStatus.Degraded : ScriptHealthStatus.Healthy;
    }

    private static string Reason(string path, string measure, double rate, double baseline)
    {
        return $"{NameOf(path)} {measure} {Percent(rate)} (baseline {Percent(baseline)})";
    }

    private static string NameOf(string path) => path.StartsWith("$.", StringComparison.Ordinal) ? path[2..] : path;

    private static string Percent(double rate) =>
        string.Create(CultureInfo.InvariantCulture, $"{Math.Round(rate * 100, MidpointRounding.AwayFromZero):0}%");

    private static HealthFile Load(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return new HealthFile();
            }

            return Parse(File.ReadAllText(path));
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
        {
            return new HealthFile();
        }
    }

    private static HealthFile Parse(string json)
    {
        try
        {
            var file = JsonSerializer.Deserialize<HealthFile>(json, FileOptions);
            return file is { Version: FileVersion, Paths: not null } && file.Paths.Values.All(IsComplete) ? file : new HealthFile();
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
        {
            return new HealthFile();
        }
    }

    private static bool IsComplete(PathState? state) =>
        state is { Fill: not null, Valid: not null, Stamps: not null, Fingerprints: not null, ReferenceUrls: not null, Pages: not null }
        && state.Stamps.All(stamp => stamp is not null)
        && state.Fingerprints.All(fingerprint => fingerprint is not null)
        && state.ReferenceUrls.All(url => url is not null)
        && state.Pages.All(page => page is { Page: not null, Value: not null });

    private static void Save(string path, HealthFile file)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(file, FileOptions));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    // One lock file for the folder; it is not a health file, so no script's history ever sees it.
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

    private sealed class HealthFile
    {
        public int Version { get; set; } = FileVersion;

        public int Observations { get; set; }

        public DateTimeOffset? DecayedSince { get; set; }

        public string? RejectedReason { get; set; }

        public Dictionary<string, PathState> Paths { get; set; } = [];
    }

    private sealed class PathState
    {
        public int Seen { get; set; }

        public List<double> Fill { get; set; } = [];

        public List<double> Valid { get; set; } = [];

        public List<Stamp> Stamps { get; set; } = [];

        public double? BaselineFill { get; set; }

        public double? BaselineValid { get; set; }

        public List<string> Fingerprints { get; set; } = [];

        public List<string> ReferenceUrls { get; set; } = [];

        public double? BaselineVariety { get; set; }

        public List<PageValue> Pages { get; set; } = [];
    }

    private sealed class Stamp
    {
        public DateTimeOffset At { get; set; }

        public string? Page { get; set; }
    }

    private sealed class PageValue
    {
        public string? Page { get; set; }

        public DateTimeOffset? At { get; set; }

        public string? Value { get; set; }
    }
}
