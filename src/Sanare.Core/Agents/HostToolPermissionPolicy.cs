#pragma warning disable GHCP001 // PermissionDecision is experimental; its use is confined to this file.

using GitHub.Copilot;
using PermissionDecision = GitHub.Copilot.Rpc.PermissionDecision;

namespace Sanare.Core.Agents;

/// <summary>
/// Approves calls to the named MCP servers and host tools, and rejects every other harness permission request, such
/// as shell commands and file reads or writes.
/// </summary>
internal sealed class HostToolPermissionPolicy(IEnumerable<string> mcpServerNames, IEnumerable<string> hostToolNames)
{
    private readonly HashSet<string> _mcpServerNames = new(mcpServerNames, StringComparer.Ordinal);
    private readonly HashSet<string> _hostToolNames = new(hostToolNames, StringComparer.Ordinal);

    public Task<PermissionDecision> HandleAsync(PermissionRequest request, PermissionInvocation invocation) =>
        Task.FromResult(IsAllowed(request)
            ? PermissionDecision.ApproveOnce()
            : PermissionDecision.Reject(
                $"Sanare agents may only call tools from: {string.Join(", ", _mcpServerNames.Concat(_hostToolNames))}."));

    internal bool IsAllowed(PermissionRequest request) => request switch
    {
        PermissionRequestMcp mcp => _mcpServerNames.Contains(mcp.ServerName),
        PermissionRequestCustomTool tool => _hostToolNames.Contains(tool.ToolName),
        _ => false,
    };
}
