using System.Diagnostics;
using System.Text.Json;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;

namespace Sanare.Sample.Commands;

internal static class SingleCommand
{
    public static readonly SampleCommand Command = new(
        "single",
        "Extract one page: an agent writes a script once, later runs reuse it without a model.",
        """
        single [url] [--schema <file.schema.json>] [--expect <expected.json>] [common options]
          url       the page, default https://example.com
          --schema  a JSON Schema file (ExtractAsync(url, schema)); default is the WebPageInfo record (ExtractAsync<WebPageInfo>(url))
          --expect  a hand-checked expected result to compare the data with
        """,
        ["--schema", "--expect", .. CommandLine.CommonValues],
        CommandLine.CommonFlags,
        RunAsync);

    private static async Task<int> RunAsync(CommandLine command, CancellationToken cancellationToken)
    {
        var url = new Uri(command.Positionals.Count > 0 ? command.Positionals[0] : "https://example.com");
        var schemaFile = command.Value("--schema");
        var schema = schemaFile is null ? SchemaJson.Create<WebPageInfo>() : SchemaJson.Parse(File.ReadAllText(schemaFile));

        await using var runtime = await SampleRuntime.CreateAsync(command, cancellationToken);
        var before = runtime.Store.Find(url, schema);
        Console.WriteLine($"Extracting {schemaFile ?? nameof(WebPageInfo)} from {url}");
        Console.WriteLine(before is null
            ? $"Script store {runtime.Store.Directory}: no script for this page and schema yet"
            : $"Script store {runtime.Store.Directory}: script at commit {before.Commit[..8]}");

        var stopwatch = Stopwatch.StartNew();
        var data = schemaFile is null
            ? await ExtractTypedAsync(runtime, url, stopwatch, cancellationToken)
            : await ExtractWithSchemaAsync(runtime, url, schema, stopwatch, cancellationToken);

        if (command.Value("--expect") is { } expectedFile)
        {
            var comparison = ExpectedComparison.Compare(SchemaJson.Parse(File.ReadAllText(expectedFile)), data);
            Console.WriteLine($"\nCompared with {Path.GetFileName(expectedFile)}: {comparison.Count(field => field.Matches)} of {comparison.Count} fields match");
            foreach (var field in comparison.Where(field => !field.Matches))
            {
                Console.WriteLine($"  {field.Path}: expected {field.Expected}, got {field.Actual}");
            }
        }

        Console.WriteLine("\nScript history:");
        foreach (var revision in runtime.Store.History(url, schema))
        {
            Console.WriteLine($"  {revision.Commit[..8]} {revision.When:u} {revision.Message.Split('\n')[0]}");
        }

        return 0;
    }

    private static async Task<JsonElement> ExtractTypedAsync(SampleRuntime runtime, Uri url, Stopwatch stopwatch, CancellationToken cancellationToken)
    {
        var result = await runtime.Extractor.ExtractAsync<WebPageInfo>(url, cancellationToken);
        Console.WriteLine(SampleRuntime.Describe(result, runtime.Options, stopwatch.Elapsed));
        var data = JsonSerializer.SerializeToElement(result.Data, SchemaJson.Options);
        SampleRuntime.PrintJson(data);
        return data;
    }

    private static async Task<JsonElement> ExtractWithSchemaAsync(SampleRuntime runtime, Uri url, JsonElement schema, Stopwatch stopwatch, CancellationToken cancellationToken)
    {
        var result = await runtime.Extractor.ExtractAsync(url, schema, cancellationToken);
        Console.WriteLine(SampleRuntime.Describe(result, runtime.Options, stopwatch.Elapsed));
        SampleRuntime.PrintJson(result.Data);
        return result.Data;
    }
}
