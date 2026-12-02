using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Unit.Browser;

public class AgentBrowserMcpTests
{
    [Fact]
    public void CreateServerConfig_RunsMcpServerAttachedToTheBrowser()
    {
        var config = AgentBrowserMcp.CreateServerConfig(new Uri("http://127.0.0.1:9222"), "sanare-test");

        Assert.NotNull(config.Args);

        Assert.NotNull(config.Env);

        Assert.Equal("mcp", config.Args[^1]);
        Assert.Contains("agent-browser", string.Join(' ', [config.Command, .. config.Args]), StringComparison.Ordinal);
        Assert.Equal("http://127.0.0.1:9222/", config.Env["AGENT_BROWSER_CDP"]);
        Assert.Equal("sanare-test", config.Env["AGENT_BROWSER_SESSION"]);
    }
}
