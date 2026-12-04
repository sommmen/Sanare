namespace Sanare.Sample;

/// <summary>One sub-command of the sample: what it is called, which options it takes and how it runs.</summary>
internal sealed record SampleCommand(
    string Name,
    string Summary,
    string Usage,
    IReadOnlyList<string> ValueOptions,
    IReadOnlyList<string> Flags,
    Func<CommandLine, CancellationToken, Task<int>> RunAsync)
{
    public CommandLine Parse(IEnumerable<string> args) => CommandLine.Parse(args, ValueOptions, Flags);
}
