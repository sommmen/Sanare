using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Sanare.Core.Scripting;

// Logs one authoring run for ExtractionScriptAuthor.LoggerFactory. Only the session id, host, tool names and categorical outcomes are ever passed in.
internal sealed class AuthorLog(ILogger? logger, string sessionId)
{
    internal const string Category = "Sanare.Scripting.ExtractionScriptAuthor";

    public void Started(Uri url)
    {
        if (logger is not null)
        {
            AuthorLogMessages.SessionStarted(logger, sessionId, url.Host);
        }
    }

    public void Ended(string outcome, double elapsedMs)
    {
        if (logger is not null)
        {
            AuthorLogMessages.SessionEnded(logger, sessionId, outcome, (long)Math.Round(elapsedMs));
        }
    }

    public void ToolCalled(string tool, string source)
    {
        if (logger is not null)
        {
            AuthorLogMessages.ToolCalled(logger, sessionId, tool, source);
        }
    }

    public void ToolResult(string tool, string outcome)
    {
        if (logger is not null && outcome is "rejected" or "blocked")
        {
            AuthorLogMessages.ToolNotAccepted(logger, sessionId, tool, outcome);
        }
    }

    public void Response(AgentResponse response, IReadOnlyCollection<string> hostTools)
    {
        if (logger is null)
        {
            return;
        }

        foreach (var call in response.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>())
        {
            if (!hostTools.Contains(call.Name))
            {
                ToolCalled(call.Name, SessionTranscript.SourceHarness);
            }
        }

        if (response.Usage is { } usage)
        {
            AuthorLogMessages.TokenUsage(logger, sessionId, usage.InputTokenCount, usage.OutputTokenCount, usage.TotalTokenCount);
        }
    }
}

internal static partial class AuthorLogMessages
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Authoring session {SessionId} started for host {Host}")]
    public static partial void SessionStarted(ILogger logger, string sessionId, string host);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Authoring session {SessionId} ended: {Outcome} after {ElapsedMs} ms")]
    public static partial void SessionEnded(ILogger logger, string sessionId, string outcome, long elapsedMs);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "Authoring session {SessionId} used {InputTokens} input, {OutputTokens} output and {TotalTokens} total tokens")]
    public static partial void TokenUsage(ILogger logger, string sessionId, long? inputTokens, long? outputTokens, long? totalTokens);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "Authoring session {SessionId} called tool {Tool} ({Source})")]
    public static partial void ToolCalled(ILogger logger, string sessionId, string tool, string source);

    [LoggerMessage(EventId = 5, Level = LogLevel.Warning, Message = "Authoring session {SessionId}: tool {Tool} was {Outcome}")]
    public static partial void ToolNotAccepted(ILogger logger, string sessionId, string tool, string outcome);
}
