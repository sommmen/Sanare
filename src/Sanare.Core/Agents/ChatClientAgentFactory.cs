using GitHub.Copilot;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Sanare.Core.Agents;

/// <summary>
/// Creates agents that run directly on an <see cref="IChatClient"/>, with no Copilot runtime: host tools are called by the
/// client's function invocation and MCP servers are ignored, so such an agent cannot browse. It lets the scripted flow run
/// against a recorded or scripted client, for example in tests without a gateway.
/// </summary>
public sealed class ChatClientAgentFactory(IChatClient chatClient) : IAgentFactory
{
    /// <inheritdoc />
    public bool SupportsMcpServers => false;

    /// <inheritdoc />
    public Task<AIAgent> CreateAsync(
        string instructions,
        IReadOnlyDictionary<string, McpServerConfig>? mcpServers,
        IReadOnlyList<AIFunction>? tools,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instructions);

        var options = new ChatClientAgentOptions
        {
            ChatOptions = new ChatOptions
            {
                Instructions = instructions,
                Tools = [.. tools ?? []],
            },
        };
        return Task.FromResult<AIAgent>(new ChatClientAgent(chatClient, options));
    }
}
