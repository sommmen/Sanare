using GitHub.Copilot;

namespace Sanare.Core.Browser;

/// <summary>
/// Describes the agent-browser CLI as a stdio MCP server the Copilot harness can call, attached to a browser over CDP.
/// </summary>
public static class AgentBrowserMcp
{
    /// <summary>The MCP server name the harness registers agent-browser under.</summary>
    public const string ServerName = "agent-browser";

    /// <summary>
    /// Installs or updates the pinned agent-browser CLI (see <see cref="BrowserTooling"/>) and creates the MCP server
    /// configuration that drives the browser at <paramref name="endpoint"/> with it.
    /// </summary>
    /// <param name="endpoint">The CDP endpoint, or a Firefox WebDriver BiDi <c>ws://</c> URL, of the browser to attach to.</param>
    /// <param name="session">An agent-browser session name isolating this browser from other agents on the machine.</param>
    /// <param name="cancellationToken">Cancels the installation.</param>
    /// <exception cref="InvalidOperationException">agent-browser could not be installed, for example because pnpm is missing.</exception>
    public static async Task<McpStdioServerConfig> CreateManagedServerConfigAsync(Uri endpoint, string session, CancellationToken cancellationToken = default)
    {
        var executable = await BrowserTooling.EnsureAgentBrowserAsync(cancellationToken).ConfigureAwait(false);
        return CreateServerConfig(endpoint, session, executable);
    }

    /// <summary>Creates the MCP server configuration that drives <paramref name="browser"/>.</summary>
    /// <param name="browser">The running browser to attach to, over CDP or WebDriver BiDi.</param>
    /// <param name="session">An agent-browser session name isolating this browser from other agents on the machine.</param>
    /// <param name="executablePath">The agent-browser executable; the one on <c>PATH</c> when omitted.</param>
    public static McpStdioServerConfig CreateServerConfig(IBrowserSession browser, string session, string? executablePath = null)
    {
        ArgumentNullException.ThrowIfNull(browser);
        return CreateServerConfig(browser.Endpoint, session, executablePath);
    }

    /// <summary>Creates the MCP server configuration that drives the browser at <paramref name="cdpEndpoint"/>.</summary>
    /// <param name="cdpEndpoint">The CDP endpoint, or a Firefox WebDriver BiDi <c>ws://</c> URL, of the browser to attach to.</param>
    /// <param name="session">An agent-browser session name isolating this browser from other agents on the machine.</param>
    /// <param name="executablePath">The agent-browser executable; the one on <c>PATH</c> when omitted.</param>
    public static McpStdioServerConfig CreateServerConfig(Uri cdpEndpoint, string session, string? executablePath = null)
    {
        ArgumentNullException.ThrowIfNull(cdpEndpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(session);

        // pnpm installs agent-browser on PATH as a .cmd shim on Windows, which CreateProcess cannot start without cmd.exe.
        var (command, prefix) = executablePath is { Length: > 0 }
            ? (executablePath, Array.Empty<string>())
            : OperatingSystem.IsWindows()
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
