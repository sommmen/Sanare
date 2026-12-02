using System.Diagnostics;
using System.Text.Json;
using Sanare.Core.Agents;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Sample;

// Usage: Sanare.Sample [url] [--schema <file.schema.json>] [--runs <n>]
// Without --schema the WebPageInfo record is the schema. The first run has an agent write a Playwright script; every
// later run, in this process or the next, reuses that script and calls no model at all.
var url = new Uri(args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal) ? args[0] : "https://example.com");
var schemaFile = Option("--schema");
var runs = int.TryParse(Option("--runs"), out var parsed) ? parsed : 3;
var schema = schemaFile is null ? SchemaJson.Create<WebPageInfo>() : SchemaJson.Parse(File.ReadAllText(schemaFile));

var options = OmniRouteOptions.FromEnvironment();
var store = new ScriptStore(ScriptStore.DefaultDirectory);
Console.WriteLine($"Extracting {schemaFile ?? nameof(WebPageInfo)} from {url}; scripts in {store.Directory}");

await using var browser = await BrowserLauncher.LaunchAsync(BrowserLauncher.OrderFromEnvironment());
Console.WriteLine($"{browser.GetType().Name} {browser.Protocol} endpoint: {browser.Endpoint}");
await using var agents = new CopilotAgentFactory(options);
await using var runner = new PlaywrightScriptRunner(browser);
var extractor = new ScriptedExtractor(new ExtractionScriptAuthor(agents, browser, runner), runner, store);

for (var run = 1; run <= runs; run++)
{
    var stopwatch = Stopwatch.StartNew();
    var result = await extractor.ExtractAsync(url, schema);
    var how = result.Source switch
    {
        ExtractionSource.StoredScript => "stored script, no model call",
        ExtractionSource.Authored => $"agent wrote {Path.GetFileName(result.Script.Path)} using '{options.Model}'",
        _ => $"script broke ({result.Breakage?.Failure}), agent rewrote it",
    };

    Console.WriteLine($"\nRun {run}: {how} ({stopwatch.Elapsed.TotalSeconds:0.0}s)");
    Console.WriteLine(JsonSerializer.Serialize(result.Data, new JsonSerializerOptions { WriteIndented = true }));
}

string? Option(string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}
