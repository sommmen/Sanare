using System.Text.Json;
using Sanare.Core.Agents;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Sample;

var url = new Uri(args.FirstOrDefault() ?? "https://example.com");
var options = OmniRouteOptions.FromEnvironment();
Console.WriteLine($"Extracting {nameof(WebPageInfo)} from {url} with '{options.Model}' via {options.BaseUrl}");

await using var browser = await BrowserLauncher.LaunchAsync(BrowserLauncher.OrderFromEnvironment());
Console.WriteLine($"{browser.GetType().Name} {browser.Protocol} endpoint: {browser.Endpoint}");
await using var agents = new CopilotAgentFactory(options);
var extractor = new WebPageExtractor(agents, browser.Endpoint);

var page = await extractor.ExtractAsync<WebPageInfo>(url);
Console.WriteLine(JsonSerializer.Serialize(page, new JsonSerializerOptions { WriteIndented = true }));
