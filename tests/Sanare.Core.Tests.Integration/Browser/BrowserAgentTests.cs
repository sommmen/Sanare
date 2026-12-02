using GitHub.Copilot;
using Sanare.Core.Agents;
using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Integration.Browser;

[Collection(CloakBrowserCollection.Name)]
public class BrowserAgentTests
{
    [Fact]
    public async Task Agent_ReadsPageTitleThroughCloakBrowser()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLOAKBROWSER_LICENSE_KEY")),
            "CLOAKBROWSER_LICENSE_KEY is not set.");
        await LocalOmniRoute.SkipUnlessReachableAsync(ct);

        var title = $"Sanare {Guid.NewGuid():N}";
        await using var site = StaticPageServer.Start($"<!doctype html><html><head><title>{title}</title></head><body>hi</body></html>");
        await using var browser = await CloakBrowserSession.LaunchAsync(cancellationToken: ct);
        await using var factory = new CopilotAgentFactory(LocalOmniRoute.Options);
        var agent = await factory.CreateAsync(
            "You browse the web with the agent-browser tools. Reply with the requested value only.",
            new Dictionary<string, McpServerConfig>
            {
                [AgentBrowserMcp.ServerName] = AgentBrowserMcp.CreateServerConfig(browser.CdpEndpoint, $"sanare-test-{Guid.NewGuid():N}"),
            },
            ct);

        var response = await agent.RunAsync($"Open {site.Url} and tell me the page title.", cancellationToken: ct);

        Assert.Contains(title, response.Text, StringComparison.Ordinal);
    }
}
