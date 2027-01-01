using Microsoft.Extensions.AI;

namespace Sanare.Core.Tests.Support;

/// <summary>
/// An <see cref="IChatClient"/> that plays back a fixed list of replies, one per model call, and keeps the messages each
/// call was given. It stands in for the model so the agent flow runs offline.
/// </summary>
internal sealed class ScriptedChatClient(params Func<IReadOnlyList<ChatMessage>, ChatResponse>[] replies) : IChatClient
{
    private int _next;

    /// <summary>Gets the messages each model call received, in order.</summary>
    public List<IReadOnlyList<ChatMessage>> Calls { get; } = [];

    /// <summary>A reply that calls <paramref name="tool"/> with a <c>script</c> argument, reporting <paramref name="usage"/> if given.</summary>
    public static Func<IReadOnlyList<ChatMessage>, ChatResponse> CallsTool(string tool, string script, UsageDetails? usage = null, object? alternateInputs = null) =>
        _ => new ChatResponse(new ChatMessage(
            ChatRole.Assistant,
            [new FunctionCallContent($"call-{Guid.NewGuid():N}", tool, ToolArguments(script, alternateInputs))]))
        {
            Usage = usage,
        };

    /// <summary>A reply that calls <paramref name="tool"/> with exactly <paramref name="arguments"/>.</summary>
    public static Func<IReadOnlyList<ChatMessage>, ChatResponse> CallsToolWith(string tool, Dictionary<string, object?> arguments) =>
        _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"call-{Guid.NewGuid():N}", tool, arguments)]));

    private static Dictionary<string, object?> ToolArguments(string script, object? alternateInputs)
    {
        var arguments = new Dictionary<string, object?> { ["script"] = script };
        if (alternateInputs is not null)
        {
            arguments["alternate_inputs"] = alternateInputs;
        }

        return arguments;
    }

    /// <summary>A reply that only says <paramref name="text"/>, ending the agent's turn.</summary>
    public static Func<IReadOnlyList<ChatMessage>, ChatResponse> Says(string text, UsageDetails? usage = null) =>
        _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, text)) { Usage = usage };

    /// <inheritdoc />
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var seen = messages.ToList();
        Calls.Add(seen);
        if (_next >= replies.Length)
        {
            throw new InvalidOperationException($"The scripted model was called {_next + 1} times but only has {replies.Length} replies.");
        }

        return Task.FromResult(replies[_next++](seen));
    }

    /// <inheritdoc />
    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The scripted model only answers whole responses.");

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    /// <inheritdoc />
    public void Dispose()
    {
    }
}
