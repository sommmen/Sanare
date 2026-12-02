#pragma warning disable GHCP001 // PermissionDecision is experimental; its use is confined to this file.

using GitHub.Copilot;
using PermissionDecision = GitHub.Copilot.Rpc.PermissionDecision;

namespace Sanare.Core.Agents;

/// <summary>
/// Approves tool calls to the named MCP servers and rejects every other harness permission request, such as shell
/// commands and file reads or writes.
/// </summary>
internal sealed class McpOnlyPermissionPolicy(IEnumerable<string> serverNames)
{
    private readonly HashSet<string> _serverNames = new(serverNames, StringComparer.Ordinal);

    public Task<PermissionDecision> HandleAsync(PermissionRequest request, PermissionInvocation invocation) =>
        Task.FromResult(IsAllowed(request)
            ? PermissionDecision.ApproveOnce()
            : PermissionDecision.Reject($"Sanare agents may only call tools from: {string.Join(", ", _serverNames)}."));

    internal bool IsAllowed(PermissionRequest request) =>
        request is PermissionRequestMcp mcp && _serverNames.Contains(mcp.ServerName);
}
