using System.Diagnostics;
using System.Globalization;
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
        single [url] [--schema <file.schema.json>] [--expect <expected.json>] [--price-url <url> --price-schema <file.schema.json>] [common options]
          url            the page, default https://example.com
          --schema       a JSON Schema file (ExtractAsync(url, schema)); default is the WebPageInfo record (ExtractAsync<WebPageInfo>(url))
          --expect       a hand-checked expected result to compare the data with
          --price-url    a shop page that states the price the product page does not, such as a shop's product JSON; needs --schema and --price-schema
          --price-schema a small schema with a numeric price and the variant it belongs to; it is extracted from --price-url and merged into the
                         result of --schema, which then has its price property left out and is checked again with it
        """,
        ["--schema", "--expect", "--price-url", "--price-schema", .. CommandLine.CommonValues],
        CommandLine.CommonFlags,
        RunAsync);

    private static async Task<int> RunAsync(CommandLine command, CancellationToken cancellationToken)
    {
        var url = new Uri(command.Positionals.Count > 0 ? command.Positionals[0] : "https://example.com");
        var schemaFile = command.Value("--schema");
        var schema = schemaFile is null ? SchemaJson.Create<WebPageInfo>() : SchemaJson.Parse(File.ReadAllText(schemaFile));
        var priceUrl = command.Value("--price-url") is { } shop ? new Uri(shop) : null;
        var priceSchemaFile = command.Value("--price-schema");
        if ((priceUrl is null) != (priceSchemaFile is null) || (priceUrl is not null && schemaFile is null))
        {
            throw new UsageException("--price-url and --price-schema go together, and need --schema.");
        }

        await using var runtime = await SampleRuntime.CreateAsync(command, cancellationToken);
        var before = runtime.Store.Find(url, schema);
        Console.WriteLine($"Extracting {schemaFile ?? nameof(WebPageInfo)} from {url}");
        Console.WriteLine(before is null
            ? $"Script store {runtime.Store.Directory}: no script for this page and schema yet"
            : $"Script store {runtime.Store.Directory}: script at commit {before.Commit[..8]}");

        var stopwatch = Stopwatch.StartNew();
        var data = schemaFile is null
            ? await ExtractTypedAsync(runtime, url, stopwatch, cancellationToken)
            : priceUrl is null
                ? await ExtractWithSchemaAsync(runtime, url, schema, stopwatch, cancellationToken)
                : await ExtractPricedAsync(runtime, url, schema, priceUrl, SchemaJson.Parse(File.ReadAllText(priceSchemaFile!)), stopwatch, cancellationToken);

        if (data is not { } result)
        {
            return 1;
        }

        if (command.Value("--expect") is { } expectedFile)
        {
            var comparison = ExpectedComparison.Compare(SchemaJson.Parse(File.ReadAllText(expectedFile)), result);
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

    private static async Task<JsonElement?> ExtractPricedAsync(
        SampleRuntime runtime, Uri url, JsonElement schema, Uri priceUrl, JsonElement priceSchema, Stopwatch stopwatch, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Specs from {url}, without a price property:");
        var specs = await runtime.Extractor.ExtractAsync(url, TabletPriceMerge.WithoutPrice(schema), cancellationToken);
        Console.WriteLine(SampleRuntime.Describe(specs, runtime.Options, stopwatch.Elapsed));

        Console.WriteLine($"\nPrice from {priceUrl}:");
        var shop = await runtime.Extractor.ExtractAsync(priceUrl, priceSchema, cancellationToken);
        Console.WriteLine(SampleRuntime.Describe(shop, runtime.Options, stopwatch.Elapsed));
        SampleRuntime.PrintJson(shop.Data);

        var stated = shop.Data.ValueKind == JsonValueKind.Object && shop.Data.TryGetProperty("noPrice", out var noPrice) && noPrice.ValueKind == JsonValueKind.True
            ? SchemaJson.Parse("{}")
            : shop.Data;
        var merged = TabletPriceMerge.Merge(specs.Data, stated);
        if (merged.Price is { } filled && PriceViolation(schema, filled) is { } violation)
        {
            Console.Error.WriteLine($"\nMerged price {filled.ToString(CultureInfo.InvariantCulture)} does not match the --schema price property: {violation}");
            return null;
        }

        Console.WriteLine(merged.Price is { } price
            ? $"\nMerged: price {price.ToString(CultureInfo.InvariantCulture)} (lowest variant price in euro), from variant '{merged.Variant ?? "unnamed"}'"
            : "\nMerged: the shop stated no price, so price stays null");
        SampleRuntime.PrintJson(merged.Data);
        return merged.Data;
    }

    // The merge only adds price to specs that already passed the schema without it, so price is the one property left to check.
    private static string? PriceViolation(JsonElement schema, decimal price)
    {
        if (!schema.TryGetProperty("properties", out var properties) || !properties.TryGetProperty("price", out var definition))
        {
            return null;
        }

        if (definition.TryGetProperty("type", out var type))
        {
            var types = type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Select(option => option.GetString()).ToList() : [type.GetString()];
            if (!types.Contains("number") && !(types.Contains("integer") && price == decimal.Truncate(price)))
            {
                return $"type {string.Join(" or ", types)} does not allow {price.ToString(CultureInfo.InvariantCulture)}";
            }
        }

        return Bound("minimum", bound => price < bound) ?? Bound("exclusiveMinimum", bound => price <= bound)
            ?? Bound("maximum", bound => price > bound) ?? Bound("exclusiveMaximum", bound => price >= bound);

        string? Bound(string keyword, Func<decimal, bool> fails) =>
            definition.TryGetProperty(keyword, out var limit) && limit.ValueKind == JsonValueKind.Number && limit.TryGetDecimal(out var value) && fails(value)
                ? $"{keyword} {value.ToString(CultureInfo.InvariantCulture)} is not met by {price.ToString(CultureInfo.InvariantCulture)}"
                : null;
    }
}
