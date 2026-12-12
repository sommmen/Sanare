using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;

namespace Sanare.Sample.Commands;

internal static class ConfigureCommand
{
    private const string DefaultSizes = "S,L";

    private const string UploadInputName = "upload";

    public static readonly SampleCommand Command = new(
        "configure",
        "Configure a page with script inputs: one script reads the size from Inputs and extracts its price for several sizes.",
        $"""
        configure [url] [--url <url>] [--size <list>] [--file <path>] [common options]
          url, --url  the configurator page; default a local fixture with a size select that updates a price and a file input
          --size      comma-separated sizes to configure, default {DefaultSizes}; the page's option values
          --file      a file (at most 5 MB) the script attaches to the page's file input; it is read here and handed over as bytes,
                      and the page's read-back of its name, size and first line is printed. Only the fixture shows a read-back.
        One stored script serves every size: the second size reuses it with no model call.
        """,
        ["--url", "--size", "--file", .. CommandLine.CommonValues],
        CommandLine.CommonFlags,
        RunAsync);

    private static async Task<int> RunAsync(CommandLine command, CancellationToken cancellationToken)
    {
        var explicitUrl = command.Value("--url") ?? (command.Positionals.Count > 0 ? command.Positionals[0] : null);
        var sizes = (command.Value("--size") ?? DefaultSizes).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (sizes.Length == 0)
        {
            throw new UsageException("--size needs at least one size.");
        }

        var file = ReadFile(command.Value("--file"));
        var schema = SchemaJson.Create<ConfiguratorResult>();

        await using var site = explicitUrl is null ? ConfiguratorSite.Start() : null;
        var url = explicitUrl is null ? site!.Url : new Uri(explicitUrl);
        await using var runtime = await SampleRuntime.CreateAsync(command, cancellationToken);

        Console.WriteLine($"Configuring {url} for {string.Join(", ", sizes)}{(file is null ? string.Empty : $" with file {file.FileName} ({file.Content.Length} bytes)")}");
        var authored = 0;
        foreach (var size in sizes)
        {
            var inputs = ScriptInputs.From(new ConfiguratorInputs(size));
            if (file is not null)
            {
                inputs.Files[UploadInputName] = file;
            }

            var stopwatch = Stopwatch.StartNew();
            var result = await runtime.Extractor.ExtractAsync(url, schema, inputs, template: null, cancellationToken);
            authored += result.Source == ExtractionSource.StoredScript ? 0 : 1;
            Console.WriteLine($"\nSize {size}: {SampleRuntime.Describe(result, runtime.Options, stopwatch.Elapsed)}");
            SampleRuntime.PrintJson(result.Data);
        }

        var stored = runtime.Store.List().Count(script => script.Host == url.Host);
        Console.WriteLine($"\n{sizes.Length} run{(sizes.Length == 1 ? string.Empty : "s")}, {authored} script authoring, {stored} stored script{(stored == 1 ? string.Empty : "s")} for {url.Host}");
        return 0;
    }

    // Checked here as well, so an oversized file stops the command before a browser or model starts; Sanare checks it again.
    private static ScriptFile? ReadFile(string? path)
    {
        if (path is null)
        {
            return null;
        }

        var info = new FileInfo(path);
        if (!info.Exists)
        {
            throw new UsageException($"--file {path} does not exist.");
        }

        if (info.Length > ScriptInputs.MaxFileBytes)
        {
            throw new UsageException($"--file {info.Name} is {info.Length} bytes; file inputs are limited to {ScriptInputs.MaxFileBytes / 1048576} MB.");
        }

        return new ScriptFile(info.Name, MimeTypeOf(info.Extension), File.ReadAllBytes(path));
    }

    private static string MimeTypeOf(string extension) => extension.ToLowerInvariant() switch
    {
        ".txt" or ".md" => "text/plain",
        ".json" => "application/json",
        ".csv" => "text/csv",
        ".pdf" => "application/pdf",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        _ => "application/octet-stream",
    };

    private sealed record ConfiguratorInputs(string Size);

    // ReSharper disable NotAccessedPositionalProperty.Local - read reflectively by SchemaJson
    private sealed record ConfiguratorResult(
        [property: Description("The size the page was configured for, as the option's value attribute, such as 'S'.")] string Size,
        [property: Description("The price text the page shows for that size, such as '€ 19.00'.")] string Price,
        [property: Description("What the page shows about the uploaded file when the Inputs carry a file; null when there is no file or no read-back.")] UploadInfo? Upload);

    private sealed record UploadInfo(string? Name, string? Size, string? FirstLine);
}
