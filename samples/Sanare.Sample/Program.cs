using System.Diagnostics;
using System.Text.Json;
using Sanare.Core.Agents;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Sample;

// Usage: Sanare.Sample [url] [--schema <file.schema.json>] [--expect <expected.json>]
// One call to Sanare per run. On the first run the git script store in .sanare/scripts is empty, so an agent writes a
// Playwright script and it is committed. Every later run reads the committed script and calls no model at all.
var url = new Uri(args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal) ? args[0] : "https://example.com");
var schemaFile = Option("--schema");
var schema = schemaFile is null ? SchemaJson.Create<WebPageInfo>() : SchemaJson.Parse(File.ReadAllText(schemaFile));

var options = OmniRouteOptions.FromEnvironment();
var store = new ScriptStore(ScriptStore.DefaultDirectory);
var before = store.Find(url, schema);
Console.WriteLine($"Extracting {schemaFile ?? nameof(WebPageInfo)} from {url}");
Console.WriteLine(before is null
    ? $"Script store {store.Directory}: no script for this page and schema yet"
    : $"Script store {store.Directory}: script at commit {before.Commit[..8]}");

await using var browser = await BrowserLauncher.LaunchAsync(BrowserLauncher.OrderFromEnvironment());
await using var agents = new CopilotAgentFactory(options);
await using var runner = new PlaywrightScriptRunner(browser);
var extractor = new ScriptedExtractor(new ExtractionScriptAuthor(agents, browser, runner), runner, store);

var stopwatch = Stopwatch.StartNew();
var result = await extractor.ExtractAsync(url, schema);
Console.WriteLine(result.Source switch
{
    ExtractionSource.StoredScript => $"Ran the committed script {result.Script.Commit[..8]}, no model call ({stopwatch.Elapsed.TotalSeconds:0.0}s)",
    ExtractionSource.Authored => $"Agent ('{options.Model}') wrote {Path.GetFileName(result.Script.Path)}, committed as {result.Script.Commit[..8]} ({stopwatch.Elapsed.TotalSeconds:0.0}s)",
    _ => $"Committed script broke ({result.Breakage?.Failure}); agent rewrote it, committed as {result.Script.Commit[..8]} ({stopwatch.Elapsed.TotalSeconds:0.0}s)",
});
Console.WriteLine(JsonSerializer.Serialize(result.Data, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

if (Option("--expect") is { } expectedFile)
{
    var comparison = ExpectedComparison.Compare(SchemaJson.Parse(File.ReadAllText(expectedFile)), result.Data);
    var matched = comparison.Count(field => field.Matches);
    Console.WriteLine($"\nCompared with {Path.GetFileName(expectedFile)}: {matched} of {comparison.Count} fields match");
    foreach (var field in comparison.Where(field => !field.Matches))
    {
        Console.WriteLine($"  {field.Path}: expected {field.Expected}, got {field.Actual}");
    }
}

Console.WriteLine("\nScript history:");
foreach (var revision in store.History(url, schema))
{
    Console.WriteLine($"  {revision.Commit[..8]} {revision.When:u} {revision.Message.Split('\n')[0]}");
}

string? Option(string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}
