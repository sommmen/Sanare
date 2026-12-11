using GitHub.Copilot;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Sanare.Core.Agents;

/// <summary>
/// Creates Microsoft Agent Framework agents that run inside the GitHub Copilot harness, with completions
/// routed through an OmniRoute gateway instead of Copilot's own backend.
/// </summary>
/// <remarks>
/// One <see cref="CopilotClient"/> (the <c>copilot</c> runtime process) is started lazily and shared by every
/// agent the factory creates; dispose the factory to stop it.
/// </remarks>
public sealed class CopilotAgentFactory : IAgentFactory, IAsyncDisposable
{
    private readonly OmniRouteOptions _options;
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private CopilotClient? _client;
    private bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="CopilotAgentFactory"/> class.</summary>
    public CopilotAgentFactory(OmniRouteOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <inheritdoc />
    public bool SupportsMcpServers => true;

    /// <inheritdoc />
    public string? Model => _options.Model;

    /// <summary>Creates an agent whose instructions are appended to the harness's own system message.</summary>
    /// <param name="instructions">Instructions appended to the harness's system message.</param>
    /// <param name="mcpServers">
    /// MCP servers whose tools the agent may call, keyed by server name. The harness's built-in tools stay unavailable.
    /// </param>
    /// <param name="cancellationToken">Cancels starting the runtime.</param>
    /// <exception cref="CopilotRuntimeUnavailableException">The <c>copilot</c> runtime could not be started.</exception>
    public Task<AIAgent> CreateAsync(
        string instructions,
        IReadOnlyDictionary<string, McpServerConfig>? mcpServers = null,
        CancellationToken cancellationToken = default) =>
        CreateAsync(instructions, mcpServers, tools: null, cancellationToken);

    /// <summary>Creates an agent that may also call host-implemented <paramref name="tools"/>.</summary>
    /// <param name="instructions">Instructions appended to the harness's system message.</param>
    /// <param name="mcpServers">MCP servers whose tools the agent may call, keyed by server name.</param>
    /// <param name="tools">Host tools the agent may call, implemented in this process.</param>
    /// <param name="cancellationToken">Cancels starting the runtime.</param>
    /// <exception cref="CopilotRuntimeUnavailableException">The <c>copilot</c> runtime could not be started.</exception>
    public async Task<AIAgent> CreateAsync(
        string instructions,
        IReadOnlyDictionary<string, McpServerConfig>? mcpServers,
        IReadOnlyList<AIFunction>? tools,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instructions);

        var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
        return client.AsAIAgent(CreateSessionConfig(_options, instructions, mcpServers, tools));
    }

    internal static SessionConfig CreateSessionConfig(
        OmniRouteOptions options,
        string instructions,
        IReadOnlyDictionary<string, McpServerConfig>? mcpServers = null,
        IReadOnlyList<AIFunction>? tools = null)
    {
        var config = CreateBaseSessionConfig(options, instructions);
        mcpServers ??= new Dictionary<string, McpServerConfig>();
        tools ??= [];
        if (mcpServers.Count > 0 || tools.Count > 0)
        {
            // AvailableTools would also filter out MCP and host tools, so the built-in tools are fenced off by the
            // permission handler instead.
            config.AvailableTools = null;
            config.McpServers = mcpServers.ToDictionary();
            config.Tools = [.. tools];
            config.OnPermissionRequest =
                new HostToolPermissionPolicy(mcpServers.Keys, tools.Select(tool => tool.Name)).HandleAsync;
        }

        return config;
    }

    private static SessionConfig CreateBaseSessionConfig(OmniRouteOptions options, string instructions) => new()
    {
        Model = options.Model,
        Provider = new ProviderConfig
        {
            Type = "openai",
            WireApi = "chat-completions",
            BaseUrl = options.BaseUrl.ToString(),
            ApiKey = options.ApiKey,
        },
        SystemMessage = new SystemMessageConfig
        {
            Mode = SystemMessageMode.Append,
            Content = instructions,
        },
        // Sanare agents get no harness tools yet; without an explicit empty list the harness exposes its
        // built-in shell and file tools.
        AvailableTools = [],
    };

    private async Task<CopilotClient> ClientAsync(CancellationToken cancellationToken)
    {
        if (_client is not null)
        {
            return _client;
        }

        await _startGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_client is not null)
            {
                return _client;
            }

            var client = new CopilotClient(new CopilotClientOptions());
            try
            {
                await client.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                await client.DisposeAsync().ConfigureAwait(false);
                if (exception is OperationCanceledException)
                {
                    throw;
                }

                throw new CopilotRuntimeUnavailableException(
                    $"The Copilot runtime could not be started; an authenticated 'copilot' CLI is required. ({exception.Message})",
                    exception);
            }

            _client = client;
            return client;
        }
        finally
        {
            _startGate.Release();
        }
    }

    /// <summary>Stops the <c>copilot</c> runtime, if it was started.</summary>
    public async ValueTask DisposeAsync()
    {
        CopilotClient? client;

        // Waiting on the gate lets an in-flight start finish and publish its client before it is taken here.
        // The semaphore is deliberately never disposed so that waiters see _disposed, not ObjectDisposedException from the gate.
        await _startGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            client = _client;
            _client = null;
        }
        finally
        {
            _startGate.Release();
        }

        if (client is not null)
        {
            // A runtime process has been observed outliving a plain dispose, so stop it forcibly first.
            try
            {
                await client.ForceStopAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
            }

            await client.DisposeAsync().ConfigureAwait(false);
        }
    }
}
