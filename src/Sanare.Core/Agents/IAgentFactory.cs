using GitHub.Copilot;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Sanare.Core.Agents;

/// <summary>Creates the agents that author scripts: harness-backed in production, any <see cref="IChatClient"/> elsewhere.</summary>
public interface IAgentFactory
{
    /// <summary>Gets whether agents this factory creates can call MCP servers, such as agent-browser, to browse.</summary>
    bool SupportsMcpServers { get; }

    /// <summary>Gets the name of the model the agents run on, recorded in session transcripts, or <see langword="null"/> when the factory does not know it.</summary>
    string? Model => null;

    /// <summary>Creates an agent that may call the given MCP servers' tools and host-implemented <paramref name="tools"/>.</summary>
    /// <param name="instructions">Instructions the agent follows.</param>
    /// <param name="mcpServers">MCP servers whose tools the agent may call, keyed by server name.</param>
    /// <param name="tools">Host tools the agent may call, implemented in this process.</param>
    /// <param name="cancellationToken">Cancels creating the agent.</param>
    Task<AIAgent> CreateAsync(
        string instructions,
        IReadOnlyDictionary<string, McpServerConfig>? mcpServers,
        IReadOnlyList<AIFunction>? tools,
        CancellationToken cancellationToken = default);
}
