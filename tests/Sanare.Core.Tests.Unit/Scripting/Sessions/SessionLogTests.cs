using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Sanare.Core.Scripting;

namespace Sanare.Core.Tests.Unit.Scripting.Sessions;

public sealed class SessionLogTests : IDisposable
{
    private static readonly Uri Url = new("https://shop.example/products/widget");
    private static readonly JsonElement Schema = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"sanare-sessions-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Start_CreatesAFlushedJsonlTranscriptNamedByASortableSessionId()
    {
        var log = new SessionLog(_directory, timeProvider: _time);

        using var transcript = log.Start(Url, Schema, "daily-coding", "the old script broke");
        transcript.Prompt("write a script");
        transcript.ToolCall("run_script", JsonDocument.Parse("""{"script":"return 1;"}""").RootElement, SessionTranscript.SourceHost);

        Assert.Matches(@"^20261201T090000Z-[0-9a-f]{8}$", transcript.Id);
        Assert.Equal(Path.Combine(log.Directory!, transcript.Id + ".jsonl"), log.PathFor(transcript.Id));
        var events = Read(log.PathFor(transcript.Id)!);
        Assert.Equal(["session", "prompt", "tool_call"], events.Select(line => line.GetProperty("type").GetString()));
        Assert.Equal(transcript.Id, events[0].GetProperty("id").GetString());
        Assert.Equal(Url.ToString(), events[0].GetProperty("url").GetString());
        Assert.Equal("daily-coding", events[0].GetProperty("model").GetString());
        Assert.Equal("the old script broke", events[0].GetProperty("reason").GetString());
        Assert.Equal(12, events[0].GetProperty("schemaHash").GetString()!.Length);
        Assert.Equal("return 1;", events[2].GetProperty("arguments").GetProperty("script").GetString());
    }

    [Fact]
    public void End_IsWrittenOnceAndRecordsTheOutcome()
    {
        var log = new SessionLog(_directory, timeProvider: _time);
        using var transcript = log.Start(Url, Schema, model: null, reason: null);

        _time.Advance(TimeSpan.FromSeconds(3));
        transcript.End(SessionTranscript.OutcomeFailed, "no luck");
        transcript.End(SessionTranscript.OutcomeAccepted, error: null);

        var end = Assert.Single(Read(log.PathFor(transcript.Id)!), line => line.GetProperty("type").GetString() == "end");
        Assert.Equal("failed", end.GetProperty("outcome").GetString());
        Assert.Equal(3000, end.GetProperty("elapsedMs").GetDouble());
        Assert.Equal("no luck", end.GetProperty("error").GetString());
    }

    [Fact]
    public void Truncate_CutsATextFieldAtTheByteLimitWithAMarkerAndKeepsWholeCharacters()
    {
        var text = new string('é', 10);

        var cut = SessionTranscript.Truncate(text, 7);

        Assert.Equal("ééé[truncated 14 bytes]", cut);
        Assert.Equal("short", SessionTranscript.Truncate("short", 100));
    }

    [Fact]
    public void ToolResult_TruncatesALargeResultWithTheMarker()
    {
        var log = new SessionLog(_directory, new SessionLogOptions { MaxFieldBytes = 100 }, _time);
        using var transcript = log.Start(Url, Schema, model: null, reason: null);

        transcript.ToolResult("run_script", new string('x', 1000), "ok", elapsedMs: 12, SessionTranscript.SourceHost);

        var result = Read(log.PathFor(transcript.Id)!)[^1].GetProperty("result").GetString();
        Assert.Equal(new string('x', 100) + "[truncated 900 bytes]", result);
    }

    [Fact]
    public void Write_StopsDetailAtTheFileCapWithOneTruncatedEventButStillWritesTheEnd()
    {
        var log = new SessionLog(_directory, new SessionLogOptions { MaxTranscriptBytes = 600 }, _time);
        using var transcript = log.Start(Url, Schema, model: null, reason: null);

        for (var i = 0; i < 20; i++)
        {
            transcript.Assistant(new string('a', 100));
        }

        transcript.End(SessionTranscript.OutcomeAccepted, error: null);

        var types = Read(log.PathFor(transcript.Id)!).Select(line => line.GetProperty("type").GetString()).ToList();
        Assert.Single(types, "truncated");
        Assert.Equal("end", types[^1]);
        Assert.True(new FileInfo(log.PathFor(transcript.Id)!).Length < 1200);
    }

    [Fact]
    public void Start_KeepsTheNewestTranscriptsAndDeletesOlderOnes()
    {
        var log = new SessionLog(_directory, new SessionLogOptions { MaxSessions = 3 }, _time);
        var ids = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            using var transcript = log.Start(Url, Schema, model: null, reason: null);
            ids.Add(transcript.Id);
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        var kept = Directory.EnumerateFiles(_directory).Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal);
        Assert.Equal(ids.TakeLast(3), kept);
    }

    [Fact]
    public void Start_WithZeroMaxSessions_WritesNothingButStillIssuesAnId()
    {
        var log = new SessionLog(_directory, new SessionLogOptions { MaxSessions = 0 }, _time);

        using var transcript = log.Start(Url, Schema, model: null, reason: null);
        transcript.Prompt("hello");
        transcript.End(SessionTranscript.OutcomeFailed, error: null);

        Assert.False(log.Enabled);
        Assert.NotEmpty(transcript.Id);
        Assert.Null(log.PathFor(transcript.Id));
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public void Start_WithNoDirectory_WritesNothing()
    {
        using var transcript = SessionLog.None.Start(Url, Schema, model: null, reason: null);

        transcript.Prompt("hello");

        Assert.NotEmpty(transcript.Id);
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public void Prune_DeletesTranscriptsOfSessionsOlderThanTheGivenAge()
    {
        var log = new SessionLog(_directory, timeProvider: _time);
        using (log.Start(Url, Schema, model: null, reason: null))
        {
        }

        _time.Advance(TimeSpan.FromDays(10));
        string recent;
        using (var transcript = log.Start(Url, Schema, model: null, reason: null))
        {
            recent = transcript.Id;
        }

        Assert.Equal(1, log.Prune(TimeSpan.FromDays(5)));
        Assert.Equal([recent], Directory.EnumerateFiles(_directory).Select(Path.GetFileNameWithoutExtension));
    }

    [Fact]
    public void RecordResponse_AddsAssistantTextHarnessToolCallsAndUsageButNotTheHostTools()
    {
        var log = new SessionLog(_directory, timeProvider: _time);
        using var transcript = log.Start(Url, Schema, model: null, reason: null);
        var response = new AgentResponse(
        [
            new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("a", "agent-browser-open", new Dictionary<string, object?> { ["url"] = "https://shop.example" }),
                new FunctionCallContent("b", "run_script", new Dictionary<string, object?> { ["script"] = "return 1;" }),
            ]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("a", "opened")]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("b", "ok: {}")]),
            new ChatMessage(ChatRole.Assistant, "All done."),
        ])
        {
            Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5, TotalTokenCount = 15 },
        };

        transcript.RecordResponse(response, ["run_script", "submit_script"]);

        var events = Read(log.PathFor(transcript.Id)!).Skip(1).ToList();
        Assert.Equal(["tool_call", "tool_result", "assistant", "usage"], events.Select(line => line.GetProperty("type").GetString()));
        Assert.Equal("agent-browser-open", events[0].GetProperty("name").GetString());
        Assert.Equal("harness", events[0].GetProperty("source").GetString());
        Assert.Equal("opened", events[1].GetProperty("result").GetString());
        Assert.Equal("All done.", events[2].GetProperty("text").GetString());
        Assert.Equal(15, events[3].GetProperty("totalTokens").GetInt64());
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static List<JsonElement> Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        var lines = new List<JsonElement>();
        while (reader.ReadLine() is { } line)
        {
            lines.Add(JsonDocument.Parse(line).RootElement.Clone());
        }

        return lines;
    }
}
