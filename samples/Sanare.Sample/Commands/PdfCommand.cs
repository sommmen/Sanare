using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Throttling;

namespace Sanare.Sample.Commands;

internal static class PdfCommand
{
    private const string Script = """
        var pdf = await Http.GetPdfTextAsync(Url);
        return JsonSerializer.Serialize(new { pages = pdf.Pages.Count, rows = pdf.Text.Split('\n') });
        """;

    public static readonly SampleCommand Command = new(
        "pdf",
        "Read the text of a PDF by URL through the script host's Http.GetPdfTextAsync, one line per table row.",
        """
        pdf <url> [--browser list] [--headed] [--min-delay <s>] [--jitter <s>]
          url  an http(s) URL of a PDF with a text layer, at most 10 MB
        Runs a fixed script, so no model is called; the request is paced by the same per-host rate limiter as page loads, and the
        cells of a table row are separated by a tab. A scanned PDF without a text layer fails with a clear error.
        """,
        ["--browser", "--min-delay", "--jitter", "--backoff", "--max-backoff", "--max-retries"],
        ["--headed", "--help"],
        RunAsync);

    private static async Task<int> RunAsync(CommandLine command, CancellationToken cancellationToken)
    {
        if (command.Positionals.Count != 1 || !Uri.TryCreate(command.Positionals[0], UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
        {
            throw new UsageException("pdf needs one absolute http or https URL of a PDF.");
        }

        var limiter = BrowserChoice.Limiter(command) ?? new HostRateLimiter();
        await using var browser = await BrowserChoice.LaunchAsync(command, limiter, cancellationToken);
        await using var runner = new PlaywrightScriptRunner(browser, TextChallengeDetector.Default, limiter);
        var schema = SchemaJson.Parse("""{"type":"object","required":["pages","rows"],"properties":{"pages":{"type":"integer"},"rows":{"type":"array","items":{"type":"string"}}}}""");

        try
        {
            var data = await runner.RunAsync(Script, url, schema, cancellationToken: cancellationToken);
            var rows = data.GetProperty("rows").EnumerateArray().Select(row => row.GetString()).ToList();
            Console.WriteLine($"{url}: {data.GetProperty("pages").GetInt32()} page(s), {rows.Count} line(s)");
            foreach (var row in rows)
            {
                Console.WriteLine(row);
            }

            return 0;
        }
        catch (ScriptBrokenException exception)
        {
            Console.Error.WriteLine($"{exception.Failure}: {exception.Message}");
            return 1;
        }
    }
}
