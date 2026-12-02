using GitHub.Copilot;

namespace Sanare.Core.Browser;

/// <summary>
/// Describes the agent-browser CLI as a stdio MCP server the Copilot harness can call, attached to a browser over CDP.
/// </summary>
public static class AgentBrowserMcp
{
    /// <summary>The MCP server name the harness registers agent-browser under.</summary>
    public const string ServerName = "agent-browser";

    /// <summary>Creates the MCP server configuration that drives the browser at <paramref name="cdpEndpoint"/>.</summary>
    /// <param name="cdpEndpoint">The DevTools endpoint of the browser to attach to.</param>
    /// <param name="session">An agent-browser session name isolating this browser from other agents on the machine.</param>
    public static McpStdioServerConfig CreateServerConfig(Uri cdpEndpoint, string session)
    {
        ArgumentNullException.ThrowIfNull(cdpEndpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(session);

        // npm installs agent-browser as a .cmd shim on Windows, which CreateProcess cannot start without cmd.exe.
        var (command, prefix) = OperatingSystem.IsWindows()
            ? ("cmd.exe", new[] { "/d", "/c", "agent-browser" })
            : ("agent-browser", Array.Empty<string>());

        return new McpStdioServerConfig
        {
            Command = command,
            Args = [.. prefix, "mcp"],
            Env = new Dictionary<string, string>
            {
                ["AGENT_BROWSER_CDP"] = cdpEndpoint.ToString(),
                ["AGENT_BROWSER_SESSION"] = session,
            },
        };
    }
}
