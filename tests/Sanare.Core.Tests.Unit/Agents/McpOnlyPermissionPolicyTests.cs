using GitHub.Copilot;
using Sanare.Core.Agents;

namespace Sanare.Core.Tests.Unit.Agents;

public class McpOnlyPermissionPolicyTests
{
    private readonly McpOnlyPermissionPolicy _policy = new(["agent-browser"]);

    [Fact]
    public void IsAllowed_ToolFromAllowedServer_IsApproved() =>
        Assert.True(_policy.IsAllowed(Mcp("agent-browser")));

    [Fact]
    public void IsAllowed_ToolFromOtherServer_IsRejected() =>
        Assert.False(_policy.IsAllowed(Mcp("github")));

    [Fact]
    public void IsAllowed_ShellCommand_IsRejected()
    {
        var shell = new PermissionRequestShell
        {
            CanOfferSessionApproval = false,
            Commands = [],
            FullCommandText = "rm -rf /",
            HasWriteFileRedirection = false,
            Intention = "clean up",
            PossiblePaths = [],
            PossibleUrls = [],
        };

        Assert.False(_policy.IsAllowed(shell));
    }

    private static PermissionRequestMcp Mcp(string serverName) => new()
    {
        ServerName = serverName,
        ToolName = "open",
        ToolTitle = "Open",
        ReadOnly = false,
    };
}
