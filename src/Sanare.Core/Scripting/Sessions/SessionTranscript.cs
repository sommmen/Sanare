using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using GitHub.Copilot;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Sanare.Core.Scripting;

/// <summary>
/// The open transcript of one authoring run. Every event is one JSON line, flushed at once, so a crash or a cancellation
/// still leaves what happened up to then. Writing never throws: a transcript that cannot be written is dropped.
/// </summary>
internal sealed class SessionTranscript : IDisposable
{
    internal const string OutcomeAccepted = "accepted";
    internal const string OutcomeFailed = "failed";
    internal const string OutcomeCancelled = "cancelled";
    internal const string SourceHost = "host";
    internal const string SourceHarness = "harness";
    internal const string ToolFailed = "failed";
    internal const string ToolCancelled = "cancelled";

    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly FileStream? _stream;
    private readonly SessionLogOptions _options;
    private readonly TimeProvider _time;
    private readonly DateTimeOffset _started;
    private readonly long _startTimestamp;
    private readonly Lock _gate = new();
    private long _bytes;
    private bool _capped;
    private bool _ended;

    public SessionTranscript(string id, FileStream? stream, SessionLogOptions options, TimeProvider time, DateTimeOffset started)
    {
        Id = id;
        _stream = stream;
        _options = options;
        _time = time;
        _started = started;
        _startTimestamp = time.GetTimestamp();
    }

    public string Id { get; }

    public long Now() => _time.GetTimestamp();

    public void WriteStart(Uri url, JsonElement schema, string? model, string? reason, ScriptInputs? inputs = null) =>
        Write("session", at: null, writer =>
        {
            writer.WriteString("id", Id);
            writer.WriteString("url", url.ToString());
            writer.WriteString("schemaHash", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(schema.GetRawText())))[..12]);
            writer.WriteString("startedAt", _started);
            writer.WriteString("model", model);
            writer.WriteString("sanareVersion", SanareInfo.Version);
            writer.WriteString("reason", reason is null ? null : Truncate(reason));
            if (inputs is { IsEmpty: false })
            {
                WriteInputs(writer, inputs);
            }
        },
        writer =>
        {
            writer.WriteString("id", Id);
            writer.WriteString("startedAt", _started);
            writer.WriteString("sanareVersion", SanareInfo.Version);
        });

    private void WriteInputs(Utf8JsonWriter writer, ScriptInputs inputs)
    {
        writer.WritePropertyName("inputs");
        writer.WriteStartObject();
        writer.WritePropertyName("values");
        WriteValueKinds(writer, inputs.Values);
        writer.WriteStartArray("files");
        foreach (var (name, file) in inputs.Files.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            writer.WriteStartObject();
            writer.WriteString("name", Truncate(name));
            writer.WriteString("fileName", Truncate(file.FileName));
            writer.WriteString("mimeType", Truncate(file.MimeType));
            writer.WriteNumber("bytes", file.Content.Length);
            writer.WriteString("sha256", Convert.ToHexStringLower(SHA256.HashData(file.Content)));
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    // Caller values may be credentials or personal data, so only their names and JSON kinds are logged.
    private void WriteValueKinds(Utf8JsonWriter writer, JsonElement values)
    {
        if (values.ValueKind != JsonValueKind.Object)
        {
            writer.WriteStringValue(values.ValueKind.ToString());
            return;
        }

        writer.WriteStartObject();
        foreach (var property in values.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
        {
            writer.WriteString(Truncate(property.Name), property.Value.ValueKind.ToString());
        }

        writer.WriteEndObject();
    }

    public void Prompt(string prompt) => Write("prompt", at: null, writer => writer.WriteString("text", Truncate(prompt)));

    public void Assistant(string text, DateTimeOffset? at = null) => Write("assistant", at, writer => writer.WriteString("text", Truncate(text)));

    public void ToolCall(string name, JsonElement? arguments, string source, string? callId = null, DateTimeOffset? at = null) =>
        Write("tool_call", at, writer =>
        {
            writer.WriteString("name", name);
            writer.WriteString("source", source);
            writer.WriteString("callId", callId);
            if (arguments is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } value)
            {
                writer.WritePropertyName("arguments");
                WriteLimited(writer, value);
            }
        });

    public void ToolResult(string name, string? result, string outcome, double? elapsedMs, string source, string? callId = null, DateTimeOffset? at = null) =>
        Write("tool_result", at, writer =>
        {
            writer.WriteString("name", name);
            writer.WriteString("source", source);
            writer.WriteString("callId", callId);
            writer.WriteString("outcome", outcome);
            if (elapsedMs is { } elapsed)
            {
                writer.WriteNumber("elapsedMs", Math.Round(elapsed));
            }

            writer.WriteString("result", result is null ? null : Truncate(result));
        });

    public void Draft(string tool, string script, string outcome) =>
        Write("draft", at: null, writer =>
        {
            writer.WriteString("tool", tool);
            writer.WriteString("outcome", outcome);
            writer.WriteString("script", Truncate(script));
        });

    public void Usage(long? inputTokens, long? outputTokens, long? totalTokens) =>
        Write("usage", at: null, writer =>
        {
            WriteNumber(writer, "inputTokens", inputTokens);
            WriteNumber(writer, "outputTokens", outputTokens);
            WriteNumber(writer, "totalTokens", totalTokens);
        });

    public void End(string outcome, string? error)
    {
        lock (_gate)
        {
            if (_ended)
            {
                return;
            }

            _ended = true;
        }

        Write("end", at: null, writer =>
        {
            writer.WriteString("outcome", outcome);
            writer.WriteNumber("elapsedMs", Math.Round(_time.GetElapsedTime(_startTimestamp).TotalMilliseconds));
            writer.WriteString("error", error is null ? null : Truncate(error));
        },
        writer =>
        {
            writer.WriteString("outcome", outcome);
            writer.WriteNumber("elapsedMs", Math.Round(_time.GetElapsedTime(_startTimestamp).TotalMilliseconds));
        });
    }

    // The tool results are plain sentences that start with their verdict, see ExtractionScriptAuthor.
    public static string ToolOutcome(string result) =>
        result.StartsWith("rejected", StringComparison.Ordinal) ? "rejected"
        : result.StartsWith("blocked", StringComparison.Ordinal) ? "blocked"
        : result.StartsWith("failed", StringComparison.Ordinal) ? "failed"
        : "ok";

    /// <summary>
    /// Adds what only the response shows: the assistant's messages, the harness's own tool calls (the agent-browser MCP tools, when
    /// the harness returns them) and the token usage. The host tools <paramref name="hostTools"/> are already recorded as they ran.
    /// </summary>
    public void RecordResponse(AgentResponse response, IReadOnlyCollection<string> hostTools)
    {
        if (_stream is null)
        {
            return;
        }

        var calls = new Dictionary<string, (string Name, DateTimeOffset? At)>(StringComparer.Ordinal);
        foreach (var message in response.Messages)
        {
            var text = string.Concat(message.Contents.OfType<TextContent>().Select(content => content.Text));
            if (message.Role == ChatRole.Assistant && text.Length > 0)
            {
                Assistant(text, message.CreatedAt);
            }

            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case FunctionCallContent call when !hostTools.Contains(call.Name):
                        var calledAt = EventTime(call, message);
                        calls[call.CallId] = (call.Name, calledAt);
                        var arguments = ArgumentsElement(call.Arguments);
                        ToolCall(call.Name, arguments, SourceHarness, call.CallId, calledAt);
                        break;
                    case FunctionResultContent result when calls.TryGetValue(result.CallId, out var call):
                        var completedAt = EventTime(result, message);
                        var elapsed = completedAt - call.At is { } span ? span.TotalMilliseconds : (double?)null;
                        var failed = result.Exception is not null || result.RawRepresentation is ToolExecutionCompleteEvent { Data.Success: false };
                        ToolResult(call.Name, ResultText(result), failed ? ToolFailed : "ok", elapsed, SourceHarness, result.CallId, completedAt);
                        break;
                }
            }
        }

        if (response.Usage is { } usage)
        {
            Usage(usage.InputTokenCount, usage.OutputTokenCount, usage.TotalTokenCount);
        }
    }

    private static DateTimeOffset? EventTime(AIContent content, ChatMessage message) =>
        content.RawRepresentation is SessionEvent sessionEvent ? sessionEvent.Timestamp : message.CreatedAt;

    private static JsonElement? ArgumentsElement(IDictionary<string, object?>? arguments)
    {
        if (arguments is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.SerializeToElement(arguments);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static string? ResultText(FunctionResultContent result)
    {
        try
        {
            return result.Result switch
            {
                null => null,
                string text => text,
                JsonElement json => json.GetRawText(),
                var other => JsonSerializer.Serialize(other),
            };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    public double ElapsedMs(long since) => _time.GetElapsedTime(since).TotalMilliseconds;

    public void Dispose() => _stream?.Dispose();

    private static void WriteNumber(Utf8JsonWriter writer, string name, long? value)
    {
        if (value is { } number)
        {
            writer.WriteNumber(name, number);
        }
    }

    private string Truncate(string text) => Truncate(text, _options.MaxFieldBytes);

    internal static string Truncate(string text, int maxBytes)
    {
        // Every UTF-8 byte of a char is at most three per UTF-16 unit, so a short string cannot exceed the limit.
        if (text.Length <= maxBytes / 3)
        {
            return text;
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes)
        {
            return text;
        }

        var cut = maxBytes;
        while (cut > 0 && (bytes[cut] & 0xC0) == 0x80)
        {
            cut--;
        }

        return $"{Encoding.UTF8.GetString(bytes, 0, cut)}[truncated {bytes.Length - cut} bytes]";
    }

    private void WriteLimited(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                writer.WriteStringValue(Truncate(element.GetString() ?? string.Empty));
                break;
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    WriteLimited(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteLimited(writer, item);
                }

                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private bool TryBuild(MemoryStream buffer, string type, DateTimeOffset? at, Action<Utf8JsonWriter> fields)
    {
        buffer.SetLength(0);
        try
        {
            using var writer = new Utf8JsonWriter(buffer, WriterOptions);
            writer.WriteStartObject();
            writer.WriteString("type", type);
            if (type != "session")
            {
                writer.WriteString("t", at ?? _time.GetUtcNow());
            }

            fields(writer);
            writer.WriteEndObject();
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    private void Write(string type, DateTimeOffset? at, Action<Utf8JsonWriter> fields, Action<Utf8JsonWriter>? minimalFields = null)
    {
        if (_stream is null)
        {
            return;
        }

        using var buffer = new MemoryStream();
        // Unpaired surrogates in page text or a failing field callback must not fail the run: the event is dropped,
        // except the session and end events, which retry with a minimal payload so the transcript keeps its outcome.
        if (!TryBuild(buffer, type, at, fields) && (minimalFields is null || !TryBuild(buffer, type, at, minimalFields)))
        {
            return;
        }

        buffer.WriteByte((byte)'\n');
        var line = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);

        lock (_gate)
        {
            try
            {
                // The end event always fits, so a transcript never lacks its outcome.
                if (type != "end" && (_capped || _bytes + line.Length > _options.MaxTranscriptBytes))
                {
                    if (!_capped)
                    {
                        _capped = true;
                        var marker = Encoding.UTF8.GetBytes($"{{\"type\":\"truncated\",\"t\":\"{_time.GetUtcNow():O}\",\"maxBytes\":{_options.MaxTranscriptBytes}}}\n");
                        _stream.Write(marker);
                        _stream.Flush();
                        _bytes += marker.Length;
                    }

                    return;
                }

                _stream.Write(line);
                _stream.Flush();
                _bytes += line.Length;
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                // The disk is full or the folder went away: the run matters more than its transcript.
            }
        }
    }
}
