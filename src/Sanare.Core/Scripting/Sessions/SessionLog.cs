using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Sanare.Core.Scripting;

/// <summary>
/// Keeps one plain JSONL transcript per agent authoring or repair run in a folder, named by the session id that the
/// script's commit carries as <c>Sanare-Session: &lt;id&gt;</c>. Transcripts stay outside the script repository, so they
/// never add a commit or a merge; keep the folder out of source control too. Recording is best effort and never fails a run.
/// </summary>
/// <remarks>See <c>docs/agent-sessions.md</c> for the event format.</remarks>
public sealed class SessionLog
{
    private const string Extension = ".jsonl";

    private static readonly ConcurrentDictionary<string, WeakReference<FileStream>> Active = new(StringComparer.Ordinal);

    private readonly TimeProvider _time;

    /// <summary>Initializes a new instance of the <see cref="SessionLog"/> class.</summary>
    /// <param name="directory">The transcript folder, created on first use, or <see langword="null"/> to record nothing.</param>
    /// <param name="options">The retention and size limits, or <see langword="null"/> for the defaults.</param>
    /// <param name="timeProvider">The clock used for session ids and event times, or <see langword="null"/> for the system clock.</param>
    public SessionLog(string? directory, SessionLogOptions? options = null, TimeProvider? timeProvider = null)
    {
        options ??= new SessionLogOptions();
        options.Validate();
        Directory = directory is null ? null : Path.GetFullPath(directory);
        Options = options;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Gets a log that records nothing; runs still get a session id.</summary>
    public static SessionLog None { get; } = new(directory: null);

    /// <summary>Gets the transcript folder, or <see langword="null"/> when nothing is recorded.</summary>
    public string? Directory { get; }

    /// <summary>Gets the retention and size limits.</summary>
    public SessionLogOptions Options { get; }

    /// <summary>Gets whether transcripts are written at all.</summary>
    public bool Enabled => Directory is not null && Options.MaxSessions > 0;

    /// <summary>Returns where the transcript of <paramref name="sessionId"/> is, or would be, written; <see langword="null"/> when nothing is recorded.</summary>
    public string? PathFor(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return Enabled ? Path.Combine(Directory!, sessionId + Extension) : null;
    }

    /// <summary>Deletes every transcript of a session that started more than <paramref name="olderThan"/> ago.</summary>
    /// <returns>The number of transcripts deleted.</returns>
    public int Prune(TimeSpan olderThan)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(olderThan, TimeSpan.Zero);
        if (Directory is null || !System.IO.Directory.Exists(Directory))
        {
            return 0;
        }

        var cutoff = _time.GetUtcNow() - olderThan;
        var removed = 0;
        foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*" + Extension))
        {
            var started = SessionId.TryGetStart(Path.GetFileNameWithoutExtension(file)) ?? File.GetLastWriteTimeUtc(file);
            if (started < cutoff && TryDelete(file))
            {
                removed++;
            }
        }

        return removed;
    }

    internal SessionTranscript Start(Uri url, JsonElement schema, string? model, string? reason, ScriptInputs? inputs = null)
    {
        var started = _time.GetUtcNow();
        var id = SessionId.Create(started);
        if (!Enabled)
        {
            return new SessionTranscript(id, stream: null, Options, _time, started);
        }

        FileStream? stream = null;
        try
        {
            System.IO.Directory.CreateDirectory(Directory!);
            Retain(Options.MaxSessions - 1);
            for (var attempt = 0; stream is null; attempt++)
            {
                try
                {
                    stream = new FileStream(PathFor(id)!, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                }
                catch (IOException) when (attempt < 3 && File.Exists(PathFor(id)))
                {
                    id = SessionId.Create(started);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            stream?.Dispose();
            return new SessionTranscript(id, stream: null, Options, _time, started);
        }

        Track(stream);
        var transcript = new SessionTranscript(id, stream, Options, _time, started);
        transcript.WriteStart(url, schema, model, reason, inputs);
        return transcript;
    }

    // Ids sort by start time, so the oldest transcripts come first.
    private void Retain(int keep)
    {
        var files = System.IO.Directory.EnumerateFiles(Directory!, "*" + Extension).Order(StringComparer.Ordinal).ToList();
        var excess = files.Count - keep;
        foreach (var file in files)
        {
            if (excess <= 0)
            {
                break;
            }

            if (TryDelete(file))
            {
                excess--;
            }
        }
    }

    private static void Track(FileStream stream) => Active[stream.Name] = new WeakReference<FileStream>(stream);

    private static bool IsActive(string file)
    {
        if (!Active.TryGetValue(file, out var weak))
        {
            return false;
        }

        if (weak.TryGetTarget(out var stream) && stream.CanWrite)
        {
            return true;
        }

        Active.TryRemove(file, out _);
        return false;
    }

    // Unix unlinks an open file without complaint, so a transcript still being written is skipped explicitly; Windows refuses the delete anyway.
    private static bool TryDelete(string file)
    {
        if (IsActive(file))
        {
            return false;
        }

        try
        {
            File.Delete(file);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

internal static class SessionId
{
    private const string Format = "yyyyMMdd'T'HHmmss'Z'";
    private const int StampLength = 16;

    // yyyyMMddTHHmmssZ-<8 hex>: UTC, sortable by time and safe in a file name.
    public static string Create(DateTimeOffset now) =>
        $"{now.UtcDateTime.ToString(Format, CultureInfo.InvariantCulture)}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}";

    public static DateTimeOffset? TryGetStart(string id) =>
        id.Length > StampLength && DateTimeOffset.TryParseExact(id[..StampLength], Format, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start)
            ? start
            : null;
}
