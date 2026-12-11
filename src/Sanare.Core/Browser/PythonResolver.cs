using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Sanare.Core.Browser;

/// <summary>How the Python that creates the managed environments is obtained.</summary>
internal enum PythonKind
{
    /// <summary><c>SANARE_PYTHON</c> names the interpreter; it is used as is.</summary>
    Configured,

    /// <summary>A <c>python</c> or <c>python3</c> on <c>PATH</c> reports a suitable version.</summary>
    System,

    /// <summary>No suitable Python was found, so uv creates the environment with a managed CPython.</summary>
    Uv,
}

/// <summary>The outcome of <see cref="PythonResolver"/>; <paramref name="Command"/> is the interpreter for every kind but <see cref="PythonKind.Uv"/>.</summary>
internal sealed record PythonChoice(PythonKind Kind, string? Command);

/// <summary>
/// Picks the Python that creates the managed environments: <c>SANARE_PYTHON</c> when set, else a <c>python</c> or
/// <c>python3</c> on <c>PATH</c> that reports 3.10 or newer (an older one counts as not found), else uv.
/// </summary>
internal static partial class PythonResolver
{
    internal static readonly Version Minimum = new(3, 10);

    private static readonly ConcurrentDictionary<(string? Configured, string? Path), Lazy<Task<PythonChoice>>> Choices = new();

    internal static IReadOnlyList<string> Candidates { get; } = OperatingSystem.IsWindows() ? ["python", "python3"] : ["python3", "python"];

    /// <summary>Resolves from the current environment; the probe runs once per <c>SANARE_PYTHON</c> and <c>PATH</c>.</summary>
    internal static Task<PythonChoice> CurrentAsync(CancellationToken cancellationToken)
    {
        var configured = Environment.GetEnvironmentVariable(BrowserTooling.PythonVariable) is { Length: > 0 } custom ? custom : null;
        var lazy = Choices.GetOrAdd(
            (configured, Environment.GetEnvironmentVariable("PATH")),
            key => new Lazy<Task<PythonChoice>>(() => ResolveAsync(key.Configured, Candidates, ProbeAsync, CancellationToken.None)));
        return lazy.Value.WaitAsync(cancellationToken);
    }

    internal static async Task<PythonChoice> ResolveAsync(
        string? configured,
        IReadOnlyList<string> candidates,
        Func<string, CancellationToken, Task<Version?>> probe,
        CancellationToken cancellationToken)
    {
        if (configured is { Length: > 0 })
        {
            return new PythonChoice(PythonKind.Configured, configured);
        }

        foreach (var candidate in candidates)
        {
            if (await probe(candidate, cancellationToken).ConfigureAwait(false) is { } version && version >= Minimum)
            {
                return new PythonChoice(PythonKind.System, candidate);
            }
        }

        return new PythonChoice(PythonKind.Uv, null);
    }

    /// <summary>Returns the version <paramref name="output"/> of <c>python --version</c> reports, or <see langword="null"/> when it reports none.</summary>
    internal static Version? ParseVersion(string output) =>
        VersionPattern().Match(output) is { Success: true } match
            ? new Version(int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture))
            : null;

    private static async Task<Version?> ProbeAsync(string command, CancellationToken cancellationToken)
    {
        var result = await BrowserTooling.RunAsync(command, ["--version"], TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);

        // The Windows Store alias for a missing Python exits non-zero and prints a hint, so it never parses as a version.
        return result is { ExitCode: 0 } ? ParseVersion(result.Output + result.Error) : null;
    }

    [GeneratedRegex(@"\bPython (\d+)\.(\d+)")]
    private static partial Regex VersionPattern();
}
