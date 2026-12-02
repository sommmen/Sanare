using GitHub.Copilot;
using Sanare.Core.Agents;

namespace Sanare.Core.Tests.Unit.Agents;

public class CopilotAgentFactoryTests
{
    [Fact]
    public void CreateSessionConfig_RoutesCompletionsThroughOmniRoute()
    {
        var options = new OmniRouteOptions
        {
            BaseUrl = new Uri("http://gateway:9000/v1"),
            Model = "daily-coding-low",
            ApiKey = "secret",
        };

        var config = CopilotAgentFactory.CreateSessionConfig(options, "Be brief.");

        Assert.Equal("daily-coding-low", config.Model);
        Assert.NotNull(config.Provider);
        Assert.Equal("openai", config.Provider.Type);
        Assert.Equal("http://gateway:9000/v1", config.Provider.BaseUrl);
        Assert.Equal("secret", config.Provider.ApiKey);
    }

    [Fact]
    public void CreateSessionConfig_AppendsInstructionsAndExposesNoHarnessTools()
    {
        var config = CopilotAgentFactory.CreateSessionConfig(new OmniRouteOptions(), "Be brief.");

        Assert.NotNull(config.SystemMessage);
        Assert.Equal(SystemMessageMode.Append, config.SystemMessage.Mode);
        Assert.Equal("Be brief.", config.SystemMessage.Content);
        Assert.NotNull(config.AvailableTools);
        Assert.Empty(config.AvailableTools);
    }

    [Fact]
    public void CreateSessionConfig_WithMcpServers_RegistersThemBehindAPermissionGate()
    {
        var server = new McpStdioServerConfig { Command = "agent-browser", Args = ["mcp"] };

        var config = CopilotAgentFactory.CreateSessionConfig(
            new OmniRouteOptions(),
            "Be brief.",
            new Dictionary<string, McpServerConfig> { ["agent-browser"] = server });

        Assert.Same(server, config.McpServers?["agent-browser"]);
        Assert.Null(config.AvailableTools);
        Assert.NotNull(config.OnPermissionRequest);
    }
}
