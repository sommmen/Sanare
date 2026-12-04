using System.Diagnostics;
using Sanare.Core.Extraction;

namespace Sanare.Sample.Commands;

internal static class TemplateCommand
{
    private const string DefaultTemplate = "books.toscrape.com/catalogue/*/index.html";

    private static readonly string[] DefaultUrls =
    [
        "https://books.toscrape.com/catalogue/a-light-in-the-attic_1000/index.html",
        "https://books.toscrape.com/catalogue/sharp-objects_997/index.html",
    ];

    public static readonly SampleCommand Command = new(
        "template",
        "Share one stored script between pages of the same template.",
        $"""
        template [url ...] [--template <pattern>] [--schema <file.schema.json>] [common options]
          url         pages of one template, default two book pages on books.toscrape.com
          --template  a URL pattern over host and path (* within a segment, ** across segments) or any key; default {DefaultTemplate}, required with your own urls
          --schema    a JSON Schema file; default is the BookInfo record
        Extracts each page with ExtractAsync<T>(url, template, ct), or ExtractAsync(url, schema, template, ct) with --schema,
        then shows that every page resolved to the same stored script.
        """,
        ["--template", "--schema", .. CommandLine.CommonValues],
        CommandLine.CommonFlags,
        RunAsync);

    private static async Task<int> RunAsync(CommandLine command, CancellationToken cancellationToken)
    {
        var urls = (command.Positionals.Count > 0 ? command.Positionals : DefaultUrls).Select(url => new Uri(url)).ToList();
        var template = command.Value("--template")
            ?? (command.Positionals.Count > 0 ? throw new UsageException("template needs --template when you pass your own urls.") : DefaultTemplate);
        var schemaFile = command.Value("--schema");
        var schema = schemaFile is null ? SchemaJson.Create<BookInfo>() : SchemaJson.Parse(File.ReadAllText(schemaFile));

        await using var runtime = await SampleRuntime.CreateAsync(command, cancellationToken);
        Console.WriteLine($"Template: {template}");

        foreach (var url in urls)
        {
            var stopwatch = Stopwatch.StartNew();
            Console.WriteLine($"\n{url}");
            if (schemaFile is null)
            {
                var result = await runtime.Extractor.ExtractAsync<BookInfo>(url, template, cancellationToken);
                Console.WriteLine($"  {SampleRuntime.Describe(result, runtime.Options, stopwatch.Elapsed)}");
                Console.WriteLine($"  {result.Data.Title} for {result.Data.Price}, {result.Data.StarRating} stars");
            }
            else
            {
                var result = await runtime.Extractor.ExtractAsync(url, schema, template, cancellationToken);
                Console.WriteLine($"  {SampleRuntime.Describe(result, runtime.Options, stopwatch.Elapsed)}");
                SampleRuntime.PrintJson(result.Data);
            }
        }

        var scripts = urls.Select(url => runtime.Store.Find(url, schema, template)).Where(script => script is not null).Select(script => script!.Path).Distinct().ToList();
        Console.WriteLine($"\n{urls.Count} pages, {scripts.Count} stored script{(scripts.Count == 1 ? string.Empty : "s")}: {string.Join(", ", scripts.Select(Path.GetFileName))}");
        return 0;
    }
}
