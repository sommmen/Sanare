using System.Diagnostics;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;

namespace Sanare.Sample.Commands;

internal static class ScheduleCommand
{
    private const string DefaultTemplate = "books.toscrape.com/catalogue/*/index.html";

    private static readonly string[] DefaultUrls =
    [
        "https://books.toscrape.com/catalogue/a-light-in-the-attic_1000/index.html",
        "https://books.toscrape.com/catalogue/tipping-the-velvet_999/index.html",
    ];

    public static readonly SampleCommand Command = new(
        "schedule",
        "Re-extract a set of pages every interval with ExtractionScheduler; Ctrl+C stops it.",
        $"""
        schedule [url ...] [--interval <seconds>] [--runs <n>] [--schema <file.schema.json>] [--template <pattern>] [--fail-on-decay] [--reuse-browser] [common options]
          url         the pages to extract on every pass, default two book pages on books.toscrape.com
          --interval  seconds from the start of one pass to the start of the next, default 30
          --runs      how many passes to run before stopping, default 3
          --schema    a JSON Schema file; default is the BookInfo record
          --template  page template whose script the pages share, default {DefaultTemplate}
          --fail-on-decay  exit non-zero when any pass finds a script Decayed, see docs/extraction-health.md
          --reuse-browser  keep one pooled browser open across authoring and every pass instead of launching one per run; the
                           author leases it exclusively and never escalates to another backend, runs of stored scripts do;
                           a pinned --browser list launches the first backend that starts and never escalates
        """,
        ["--interval", "--runs", "--schema", "--template", .. CommandLine.CommonValues],
        [.. CommandLine.CommonFlags, "--fail-on-decay", "--reuse-browser"],
        RunAsync);

    private static async Task<int> RunAsync(CommandLine command, CancellationToken cancellationToken)
    {
        var urls = (command.Positionals.Count > 0 ? command.Positionals : DefaultUrls).Select(url => new Uri(url)).ToList();
        var interval = command.Seconds("--interval") ?? TimeSpan.FromSeconds(30);
        var runs = command.Int("--runs") ?? 3;
        if (interval <= TimeSpan.Zero || runs < 1)
        {
            throw new UsageException("--interval must be more than 0 seconds and --runs at least 1.");
        }

        var schemaFile = command.Value("--schema");
        var schema = schemaFile is null ? SchemaJson.Create<BookInfo>() : SchemaJson.Parse(File.ReadAllText(schemaFile));
        var template = command.Value("--template") ?? (command.Positionals.Count > 0 ? null : DefaultTemplate);

        await using var runtime = await SampleRuntime.CreateAsync(command, cancellationToken);
        Console.WriteLine($"Extracting {urls.Count} pages {runs} times, every {interval.TotalSeconds:0.#}s (template: {template ?? "none, one script per page"})");

        var scheduler = new ExtractionScheduler(runtime.Extractor);
        var stopwatch = Stopwatch.StartNew();
        var failed = 0;
        var decayed = false;
        await foreach (var run in scheduler.RunAsync(urls, schema, interval, runs, template, cancellationToken))
        {
            Console.WriteLine($"\nPass {run.Number} of {runs} at {run.StartedAt.ToLocalTime():HH:mm:ss}: {run.Succeeded} extracted, {run.Failed} failed");
            foreach (var result in run.Results)
            {
                Console.WriteLine(result.Extraction is { } extraction
                    ? $"  {result.Url}: {SampleRuntime.Describe(extraction, runtime.Options)}"
                    : $"  {result.Url}: failed, {result.Failure?.GetType().Name}: {result.Failure?.Message}");
            }

            Console.WriteLine($"  Script health: {run.Health.Status}");
            foreach (var script in run.Health.Scripts)
            {
                Console.WriteLine($"    {script.Script}: {SampleRuntime.DescribeHealth(script.Health)}");
            }

            foreach (var change in run.Health.Worsened)
            {
                Console.WriteLine($"    worse since the last pass: {change.Path} {change.From} -> {change.To}");
            }

            foreach (var change in run.Health.Recovered)
            {
                Console.WriteLine($"    better since the last pass: {change.Path} {change.From} -> {change.To}");
            }

            failed += run.Failed;
            decayed |= run.Health.Status == ScriptHealthStatus.Decayed;
        }

        Console.WriteLine($"\n{runs} passes in {stopwatch.Elapsed.TotalSeconds:0.0}s, {failed} page extractions failed.");
        return failed == 0 && !(decayed && command.Flag("--fail-on-decay")) ? 0 : 1;
    }
}
