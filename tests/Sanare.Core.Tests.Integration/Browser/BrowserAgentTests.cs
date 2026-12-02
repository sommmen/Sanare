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
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(BrowserLauncher.CloakBrowserLicenseVariable)),
            "CLOAKBROWSER_LICENSE_KEY is not set.");
        await LocalOmniRoute.SkipUnlessReachableAsync(ct);

        await using var browser = await BrowserAvailability.LaunchCloakBrowserOrSkipAsync(ct);
        await AssertAgentReadsPageTitleAsync(browser, ct);
    }

    [Fact]
    public async Task Agent_ReadsPageTitleThroughScrapling()
    {
        var ct = TestContext.Current.CancellationToken;
        await BrowserAvailability.SkipUnlessAvailableAsync(BrowserBackend.Scrapling, ct);
        await LocalOmniRoute.SkipUnlessReachableAsync(ct);

        await using var browser = await ScraplingBrowserSession.LaunchAsync(cancellationToken: ct);
        await AssertAgentReadsPageTitleAsync(browser, ct);
    }

    [Fact]
    public async Task Agent_ReadsPageTitleThroughCamoufox()
    {
        var ct = TestContext.Current.CancellationToken;
        await CamoufoxBrowserSessionTests.SkipUnlessInstalledAsync(ct);
        await LocalOmniRoute.SkipUnlessReachableAsync(ct);

        await using var browser = await CamoufoxBrowserSession.LaunchAsync(cancellationToken: ct);
        await AssertAgentReadsPageTitleAsync(browser, ct);
    }

    private static async Task AssertAgentReadsPageTitleAsync(IBrowserSession browser, CancellationToken ct)
    {
        var title = $"Sanare {Guid.NewGuid():N}";
        await using var site = StaticPageServer.StartWithTitle(title);
        await using var factory = new CopilotAgentFactory(LocalOmniRoute.Options);
        var agent = await factory.CreateAsync(
            "You browse the web with the agent-browser tools. Reply with the requested value only.",
            new Dictionary<string, McpServerConfig>
            {
                [AgentBrowserMcp.ServerName] = await AgentBrowserMcp.CreateManagedServerConfigAsync(browser.Endpoint, $"sanare-test-{Guid.NewGuid():N}", ct),
            },
            ct);

        var response = await agent.RunAsync($"Open {site.Url} and tell me the page title.", cancellationToken: ct);

        Assert.Contains(title, response.Text, StringComparison.Ordinal);
    }
}
