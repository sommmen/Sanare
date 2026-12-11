using System.Text.Json;
using LibGit2Sharp;
using Microsoft.Extensions.AI;
using Sanare.Core.Agents;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Tests.Support;

namespace Sanare.Core.Tests.Unit.Scripting.Sessions;

public sealed class SessionRecordingTests : IDisposable
{
    private static readonly Uri Url = new("http://127.0.0.1:1/product");
    private static readonly JsonElement Schema = SchemaJson.Create<Product>();

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"sanare-recording-{Guid.NewGuid():N}");

    // ReSharper disable once NotAccessedPositionalProperty.Local - read reflectively by SchemaJson
    private sealed record Product(string? Name);

    [Fact]
    public async Task AuthorAsync_RecordsThePromptEveryDraftTheAcceptedScriptAndTheUsage()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.RunToolName, "return \"draft\";"),
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, "return \"final\";", new UsageDetails { InputTokenCount = 7, OutputTokenCount = 3, TotalTokenCount = 10 }),
            ScriptedChatClient.Says("Submitted."));
        var log = new SessionLog(Path.Combine(_root, "sessions"));

        var authored = await Author(model, new StubRunner(), log).AuthorAsync(Url, Schema, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(authored.SessionId);
        var events = Read(log.PathFor(authored.SessionId)!);
        Assert.Equal(authored.SessionId, events[0].GetProperty("id").GetString());
        Assert.Contains("Write an extraction script", Single(events, "prompt").GetProperty("text").GetString(), StringComparison.Ordinal);
        var drafts = events.Where(line => Type(line) == "draft").ToList();
        Assert.Equal(["ok", "accepted"], drafts.Select(draft => draft.GetProperty("outcome").GetString()));
        Assert.Equal("return \"final\";", drafts[1].GetProperty("script").GetString());
        var results = events.Where(line => Type(line) == "tool_result").ToList();
        Assert.Equal(["run_script", "submit_script"], results.Select(result => result.GetProperty("name").GetString()));
        Assert.All(results, result => Assert.True(result.GetProperty("elapsedMs").GetDouble() >= 0));
        Assert.Equal("accepted", results[1].GetProperty("result").GetString());
        Assert.Equal(10, Single(events, "usage").GetProperty("totalTokens").GetInt64());
        var end = events[^1];
        Assert.Equal("end", Type(end));
        Assert.Equal("accepted", end.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task AuthorAsync_WhenTheAgentGivesUp_ExposesTheSessionIdAndRecordsTheRejectionAndAFailedEnd()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, "return \"x\";"),
            ScriptedChatClient.Says("I give up."));
        var log = new SessionLog(Path.Combine(_root, "sessions"));
        var runner = new StubRunner { Failure = new ScriptBrokenException(ScriptFailure.NoData, "nothing found") };

        var exception = await Assert.ThrowsAsync<ScriptAuthoringException>(
            () => Author(model, runner, log).AuthorAsync(Url, Schema, cancellationToken: TestContext.Current.CancellationToken));

        var events = Read(log.PathFor(exception.SessionId!)!);
        Assert.StartsWith("rejected (NoData)", Single(events, "tool_result").GetProperty("result").GetString(), StringComparison.Ordinal);
        Assert.Equal("rejected", Single(events, "draft").GetProperty("outcome").GetString());
        Assert.Equal("failed", events[^1].GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task AuthorAsync_WhenCancelled_LeavesAParseableTranscriptEndingCancelled()
    {
        using var cancellation = new CancellationTokenSource();
        var model = new ScriptedChatClient(ScriptedChatClient.CallsTool(ExtractionScriptAuthor.RunToolName, "return \"x\";"));
        var log = new SessionLog(Path.Combine(_root, "sessions"));
        var runner = new StubRunner { OnRun = () => cancellation.Cancel() };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Author(model, runner, log).AuthorAsync(Url, Schema, cancellationToken: cancellation.Token));

        var file = Assert.Single(Directory.EnumerateFiles(Path.Combine(_root, "sessions")));
        var events = Read(file);
        Assert.Equal("session", Type(events[0]));
        Assert.Equal("cancelled", events[^1].GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task AuthorAsync_WithMaxSessionsZero_WritesNoFileButStillReturnsASessionId()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, "return \"x\";"),
            ScriptedChatClient.Says("Submitted."));
        var log = new SessionLog(Path.Combine(_root, "sessions"), new SessionLogOptions { MaxSessions = 0 });

        var authored = await Author(model, new StubRunner(), log).AuthorAsync(Url, Schema, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(authored.SessionId);
        Assert.False(Directory.Exists(Path.Combine(_root, "sessions")));
    }

    [Fact]
    public async Task ExtractAsync_CommitsTheScriptWithOneSessionTrailerAndTheTranscriptExistsNextToTheStore()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, "return \"x\";"),
            ScriptedChatClient.Says("Submitted."));
        var store = new ScriptStore(Path.Combine(_root, "scripts"));
        var runner = new StubRunner();
        var extractor = new ScriptedExtractor(Author(model, runner, sessions: null), runner, store);

        var result = await extractor.ExtractAsync(Url, Schema, TestContext.Current.CancellationToken);

        Assert.NotNull(result.SessionId);
        Assert.Equal(Path.Combine(_root, "sessions"), store.DefaultSessionDirectory);
        Assert.True(File.Exists(Path.Combine(store.DefaultSessionDirectory, result.SessionId + ".jsonl")));
        using var repository = new Repository(store.Directory);
        var commit = repository.Head.Tip;
        Assert.Equal($"Add script for {Url}", commit.MessageShort);
        Assert.Single(commit.Message.Split('\n'), line => line == $"Sanare-Session: {result.SessionId}");
        Assert.Equal(result.SessionId, Assert.Single(store.History(Url, Schema)).SessionId);
        Assert.False(repository.RetrieveStatus().IsDirty);
    }

    [Fact]
    public async Task ExtractAsync_WithAnExplicitNoneLog_RecordsNoTranscript()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, "return \"x\";"),
            ScriptedChatClient.Says("Submitted."));
        var store = new ScriptStore(Path.Combine(_root, "scripts"));
        var runner = new StubRunner();
        var extractor = new ScriptedExtractor(Author(model, runner, SessionLog.None), runner, store);

        var result = await extractor.ExtractAsync(Url, Schema, TestContext.Current.CancellationToken);

        Assert.NotNull(result.SessionId);
        Assert.False(Directory.Exists(store.DefaultSessionDirectory));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            // Git marks object files read-only, which Directory.Delete refuses on Windows.
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
    }

    private static ExtractionScriptAuthor Author(ScriptedChatClient model, IScriptRunner runner, SessionLog? sessions) =>
        new(new ChatClientAgentFactory(model), new ExternalBrowserSession(new Uri("http://127.0.0.1:1")), runner, sessions);

    private static string? Type(JsonElement line) => line.GetProperty("type").GetString();

    private static JsonElement Single(List<JsonElement> events, string type) => Assert.Single(events, line => Type(line) == type);

    private static List<JsonElement> Read(string path) =>
        [.. File.ReadAllLines(path).Select(line => JsonDocument.Parse(line).RootElement.Clone())];

    private sealed class StubRunner : IScriptRunner
    {
        public ScriptBrokenException? Failure { get; init; }

        public Action? OnRun { get; init; }

        public Task<ScriptRun> RunScriptAsync(string script, Uri url, JsonElement schema, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            OnRun?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            return Failure is null
                ? Task.FromResult(new ScriptRun(JsonDocument.Parse("""{"name":"Widget"}""").RootElement.Clone(), BrowserBackend.Scrapling))
                : Task.FromException<ScriptRun>(Failure);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
