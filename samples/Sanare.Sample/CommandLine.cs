using System.Globalization;

namespace Sanare.Sample;

/// <summary>The arguments of one sub-command: positional values, <c>--name value</c> options and <c>--name</c> flags.</summary>
internal sealed class CommandLine
{
    public static readonly string[] CommonValues =
        ["--browser", "--store", "--remote", "--max-rewrites", "--rewrite-window", "--min-delay", "--jitter", "--backoff", "--max-backoff", "--max-retries"];

    public static readonly string[] CommonFlags = ["--headed", "--no-repair", "--help"];

    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
    private readonly HashSet<string> _flags = new(StringComparer.Ordinal);
    private readonly List<string> _positionals = [];

    private CommandLine()
    {
    }

    public IReadOnlyList<string> Positionals => _positionals;

    public bool Help => _flags.Contains("--help");

    public static CommandLine Parse(IEnumerable<string> args, IEnumerable<string> valueOptions, IEnumerable<string> flags)
    {
        var values = valueOptions.ToHashSet(StringComparer.Ordinal);
        var knownFlags = flags.ToHashSet(StringComparer.Ordinal);
        var result = new CommandLine();
        using var enumerator = args.GetEnumerator();
        while (enumerator.MoveNext())
        {
            var arg = enumerator.Current;
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                result._positionals.Add(arg);
            }
            else if (knownFlags.Contains(arg))
            {
                result._flags.Add(arg);
            }
            else if (values.Contains(arg))
            {
                result._values[arg] = enumerator.MoveNext()
                    ? enumerator.Current
                    : throw new UsageException($"{arg} needs a value.");
            }
            else
            {
                throw new UsageException($"Unknown option {arg}.");
            }
        }

        return result;
    }

    public bool Flag(string name) => _flags.Contains(name);

    public string? Value(string name) => _values.GetValueOrDefault(name);

    public int? Int(string name) =>
        Value(name) is { } text
            ? int.TryParse(text, CultureInfo.InvariantCulture, out var number) && number >= 0
                ? number
                : throw new UsageException($"{name} must be a whole number of at least 0, not '{text}'.")
            : null;

    public TimeSpan? Seconds(string name) =>
        Value(name) is { } text
            ? double.TryParse(text, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0
                ? TimeSpan.FromSeconds(seconds)
                : throw new UsageException($"{name} must be a number of seconds of at least 0, not '{text}'.")
            : null;
}
