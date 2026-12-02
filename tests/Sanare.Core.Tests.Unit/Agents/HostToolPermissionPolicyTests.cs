using GitHub.Copilot;
using Sanare.Core.Agents;

namespace Sanare.Core.Tests.Unit.Agents;

public class HostToolPermissionPolicyTests
{
    private readonly HostToolPermissionPolicy _policy = new(["agent-browser"], ["submit_extraction"]);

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

    [Fact]
    public void IsAllowed_RegisteredHostTool_IsApproved() =>
        Assert.True(_policy.IsAllowed(new PermissionRequestCustomTool { ToolName = "submit_extraction", ToolDescription = "Submit." }));

    [Fact]
    public void IsAllowed_UnregisteredHostTool_IsRejected() =>
        Assert.False(_policy.IsAllowed(new PermissionRequestCustomTool { ToolName = "delete_everything", ToolDescription = "Delete." }));

    private static PermissionRequestMcp Mcp(string serverName) => new()
    {
        ServerName = serverName,
        ToolName = "open",
        ToolTitle = "Open",
        ReadOnly = false,
    };
}
