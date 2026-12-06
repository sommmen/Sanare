using System.Diagnostics;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;

namespace Sanare.Sample.Commands;

internal static class BatchCommand
{
    private const string DefaultTemplate = "books.toscrape.com/catalogue/*/index.html";

    private static readonly string[] DefaultUrls =
    [
        "https://books.toscrape.com/catalogue/a-light-in-the-attic_1000/index.html",
        "https://books.toscrape.com/catalogue/tipping-the-velvet_999/index.html",
        "https://books.toscrape.com/catalogue/soumission_998/index.html",
    ];

    public static readonly SampleCommand Command = new(
        "batch",
        "Extract a list of URLs with ExtractBatchAsync; one failing page does not stop the rest.",
        $"""
        batch [url ...] [--schema <file.schema.json>] [--template <pattern>] [--fail-on-decay] [common options]
          url         the pages to extract, default three book pages on books.toscrape.com
          --schema    a JSON Schema file; default is the BookInfo record
          --template  page template whose script the pages share, default {DefaultTemplate}
          --fail-on-decay  exit non-zero when a script's health is Decayed, see docs/extraction-health.md
        """,
        ["--schema", "--template", .. CommandLine.CommonValues],
        [.. CommandLine.CommonFlags, "--fail-on-decay"],
        RunAsync);

    private static async Task<int> RunAsync(CommandLine command, CancellationToken cancellationToken)
    {
        var urls = (command.Positionals.Count > 0 ? command.Positionals : DefaultUrls).Select(url => new Uri(url)).ToList();
        var schemaFile = command.Value("--schema");
        var schema = schemaFile is null ? SchemaJson.Create<BookInfo>() : SchemaJson.Parse(File.ReadAllText(schemaFile));
        var template = command.Value("--template") ?? (command.Positionals.Count > 0 ? null : DefaultTemplate);

        await using var runtime = await SampleRuntime.CreateAsync(command, cancellationToken);
        Console.WriteLine($"Extracting {urls.Count} pages (template: {template ?? "none, one script per page"})");

        var stopwatch = Stopwatch.StartNew();
        var results = await runtime.Extractor.ExtractBatchAsync(urls, schema, template, cancellationToken);
        foreach (var result in results)
        {
            Console.WriteLine($"\n{result.Url}");
            if (result.Extraction is { } extraction)
            {
                Console.WriteLine($"  {SampleRuntime.Describe(extraction, runtime.Options)}");
                SampleRuntime.PrintJson(extraction.Data);
            }
            else
            {
                Console.WriteLine($"  failed: {result.Failure?.GetType().Name}: {result.Failure?.Message}");
            }
        }

        var succeeded = results.Where(result => result.Succeeded).ToList();
        var health = ExtractionRunHealth.From(results, previous: null);
        Console.WriteLine($"\nScript health: {health.Status}");
        foreach (var script in health.Scripts)
        {
            Console.WriteLine($"  {script.Script}: {SampleRuntime.DescribeHealth(script.Health)}");
        }

        Console.WriteLine(
            $"\n{succeeded.Count} of {results.Count} pages extracted in {stopwatch.Elapsed.TotalSeconds:0.0}s: " +
            $"{succeeded.Count(result => result.Extraction!.Source == ExtractionSource.Authored)} authored, " +
            $"{succeeded.Count(result => result.Extraction!.Source == ExtractionSource.StoredScript)} reused a stored script, " +
            $"{succeeded.Count(result => result.Extraction!.Source == ExtractionSource.Repaired)} repaired, " +
            $"{results.Count - succeeded.Count} failed.");
        var decayed = command.Flag("--fail-on-decay") && health.Status == ScriptHealthStatus.Decayed;
        return results.Count == succeeded.Count && !decayed ? 0 : 1;
    }
}
