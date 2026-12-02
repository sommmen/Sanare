using Sanare.Core.Agents;
using Sanare.Core.Browser;

var options = OmniRouteOptions.FromEnvironment();
Console.WriteLine($"Asking '{options.Model}' via {options.BaseUrl}");

await using var browser = await BrowserLauncher.LaunchAsync(BrowserLauncher.BackendFromEnvironment());
Console.WriteLine($"{browser.GetType().Name} DevTools endpoint: {browser.CdpEndpoint}");

await using var factory = new CopilotAgentFactory(options);
var agent = await factory.CreateAsync(
    "You browse the web with the agent-browser tools. Reply with the requested value only.",
    new Dictionary<string, GitHub.Copilot.McpServerConfig>
    {
        [AgentBrowserMcp.ServerName] = AgentBrowserMcp.CreateServerConfig(browser.CdpEndpoint, $"sanare-sample-{Environment.ProcessId}"),
    });

var response = await agent.RunAsync("Open https://example.com and tell me the page title.");
Console.WriteLine($"Title: {response.Text.Trim()}");
