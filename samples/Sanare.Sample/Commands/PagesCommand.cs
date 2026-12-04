using System.Diagnostics;
using System.Text.Json;
using Sanare.Core.Extraction;

namespace Sanare.Sample.Commands;

internal static class PagesCommand
{
    private const string DefaultUrl = "https://books.toscrape.com/catalogue/page-1.html";
    private const string DefaultTemplate = "books.toscrape.com/catalogue/page-*";

    public static readonly SampleCommand Command = new(
        "pages",
        "Follow a paginated listing with ExtractPagesAsync, one script shared by every page.",
        $"""
        pages [url] [--schema <file.schema.json>] [--template <pattern>] [--max-pages <n>] [--next-field <name>] [common options]
          url          the first page, default {DefaultUrl}
          --schema     a JSON Schema file with a next-page field; default is the BookListing record
          --template   page template whose script every page shares, default {DefaultTemplate}
          --max-pages  the most pages to extract, default 3
          --next-field the schema field holding the next page's link, default nextPage
        """,
        ["--schema", "--template", "--max-pages", "--next-field", .. CommandLine.CommonValues],
        CommandLine.CommonFlags,
        RunAsync);

    private static async Task<int> RunAsync(CommandLine command, CancellationToken cancellationToken)
    {
        var url = new Uri(command.Positionals.Count > 0 ? command.Positionals[0] : DefaultUrl);
        var schemaFile = command.Value("--schema");
        var schema = schemaFile is null ? SchemaJson.Create<BookListing>() : SchemaJson.Parse(File.ReadAllText(schemaFile));
        var template = command.Value("--template") ?? (command.Positionals.Count > 0 ? null : DefaultTemplate);
        var maxPages = command.Int("--max-pages") ?? 3;
        var nextField = command.Value("--next-field") ?? "nextPage";
        if (maxPages < 1)
        {
            throw new UsageException("--max-pages must be at least 1.");
        }

        await using var runtime = await SampleRuntime.CreateAsync(command, cancellationToken);
        Console.WriteLine($"Following {url} for up to {maxPages} pages (template: {template ?? "none, one script per page"})");

        var pages = 0;
        var stopwatch = Stopwatch.StartNew();
        await foreach (var page in runtime.Extractor.ExtractPagesAsync(
            url,
            schema,
            data => NextLink(data, nextField),
            template,
            maxPages,
            nextField,
            cancellationToken))
        {
            pages++;
            Console.WriteLine($"\nPage {pages}: {SampleRuntime.Describe(page, runtime.Options, stopwatch.Elapsed)}");
            Console.WriteLine($"  next: {NextLink(page.Data, nextField)?.ToString() ?? "none, this is the last page"}");
            SampleRuntime.PrintJson(page.Data);
            stopwatch.Restart();
        }

        Console.WriteLine($"\nExtracted {pages} page{(pages == 1 ? string.Empty : "s")}{(pages == maxPages ? $", stopped at --max-pages {maxPages}" : string.Empty)}.");
        return 0;
    }

    private static Uri? NextLink(JsonElement data, string field) =>
        data.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? new Uri(value.GetString()!, UriKind.RelativeOrAbsolute)
            : null;
}
