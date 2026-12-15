using System.Diagnostics;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Sanare.Core.Agents;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Tests.Support;

namespace Sanare.Core.Tests.Unit.Scripting;

public class ExtractionScriptAuthorLoggingTests
{
    private const string Sentinel = "SENTINEL";

    private static readonly Uri Url = new($"https://shop.example/{Sentinel}-path?token={Sentinel}-query");

    // ReSharper disable once NotAccessedPositionalProperty.Local - read reflectively by SchemaJson
    private sealed record Product(string? Name);

    [Fact]
    public async Task AuthorAsync_LogsStartEndAndTokenUsageAtInformationEvenWithoutATranscript()
    {
        var logs = new CaptureLoggerFactory();
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, "return \"ok\";"),
            ScriptedChatClient.Says("Done.", new UsageDetails { InputTokenCount = 7, OutputTokenCount = 3, TotalTokenCount = 10 }));
        var author = Author(model, new FakeRunner(_ => """{"name":"Widget"}"""), logs, SessionLog.None);

        var authored = await author.AuthorAsync(Url, SchemaJson.Create<Product>(), cancellationToken: TestContext.Current.CancellationToken);

        var information = logs.Records.Where(record => record.Level == LogLevel.Information).ToList();
        Assert.All(logs.Records, record => Assert.Equal("Sanare.Scripting.ExtractionScriptAuthor", record.Category));
        Assert.Equal(3, information.Count);
        Assert.Single(information, record => record.Message == $"Authoring session {authored.SessionId} started for host shop.example");
        Assert.Single(information, record => record.Message.StartsWith($"Authoring session {authored.SessionId} ended: accepted after ", StringComparison.Ordinal));
        Assert.Single(information, record => record.Message == $"Authoring session {authored.SessionId} used 7 input, 3 output and 10 total tokens");
    }

    [Fact]
    public async Task AuthorAsync_LogsOneFailedEndWhenTheAgentGivesUp()
    {
        var logs = new CaptureLoggerFactory();
        var author = Author(new ScriptedChatClient(ScriptedChatClient.Says("I give up.")), new FakeRunner(_ => "{}"), logs);

        var exception = await Assert.ThrowsAsync<ScriptAuthoringException>(
            () => author.AuthorAsync(Url, SchemaJson.Create<Product>(), cancellationToken: TestContext.Current.CancellationToken));

        var end = Assert.Single(logs.Records, record => record.Message.Contains(" ended: ", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, end.Level);
        Assert.StartsWith($"Authoring session {exception.SessionId} ended: failed after ", end.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuthorAsync_LogsOneCancelledEndWhenCancelled()
    {
        var logs = new CaptureLoggerFactory();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var model = new ScriptedChatClient(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });
        var author = Author(model, new FakeRunner(_ => "{}"), logs);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => author.AuthorAsync(Url, SchemaJson.Create<Product>(), cancellationToken: cts.Token));

        var end = Assert.Single(logs.Records, record => record.Message.Contains(" ended: ", StringComparison.Ordinal));
        Assert.Contains("ended: cancelled after ", end.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuthorAsync_LogsRejectedAndBlockedToolOutcomesAsWarningsAndToolCallsAsDebugWithoutAnyPayload()
    {
        var logs = new CaptureLoggerFactory();
        var inputs = ScriptInputs.From(new { size = $"{Sentinel}-input" });
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, $"return \"{Sentinel}-script\";"),
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.RunToolName, $"return \"{Sentinel}-script\"; // reads Inputs"),
            ScriptedChatClient.Says($"Stopping {Sentinel}-reply."));
        var runner = new FakeRunner(_ => throw new ScriptBrokenException(ScriptFailure.Throttled, $"{Sentinel}-exception"));
        var author = Author(model, runner, logs);

        await Assert.ThrowsAsync<ScriptBrokenException>(() => author.AuthorAsync(
            Url, SchemaJson.Create<Product>(), $"{Sentinel}-failure", $"{Sentinel}-old", null, TestContext.Current.CancellationToken, inputs: inputs));

        var warnings = logs.Records.Where(record => record.Level == LogLevel.Warning).ToList();
        Assert.Equal(2, warnings.Count);
        Assert.Contains(warnings, record => record.Message.EndsWith("tool submit_script was rejected", StringComparison.Ordinal));
        Assert.Contains(warnings, record => record.Message.EndsWith("tool run_script was blocked", StringComparison.Ordinal));
        var calls = logs.Records.Where(record => record.Level == LogLevel.Debug).Select(record => record.Message[(record.Message.IndexOf("called", StringComparison.Ordinal))..]).ToList();
        Assert.Equal(["called tool submit_script (host)", "called tool run_script (host)"], calls);
        Assert.DoesNotContain(logs.Records, record => record.Everything.Contains(Sentinel, StringComparison.OrdinalIgnoreCase));
        Assert.Single(logs.Records.Select(record => record.SessionId).Distinct());
    }

    [Fact]
    public void Response_LogsHarnessToolCallNamesAtDebugButNotTheHostTools()
    {
        var logs = new CaptureLoggerFactory();
        var response = new AgentResponse(new ChatMessage(
            ChatRole.Assistant,
            [
                new FunctionCallContent("1", "browser_snapshot", new Dictionary<string, object?> { ["selector"] = Sentinel }),
                new FunctionCallContent("2", ExtractionScriptAuthor.RunToolName, new Dictionary<string, object?> { ["script"] = Sentinel }),
            ]));

        new AuthorLog(logs.CreateLogger(AuthorLog.Category), "session-1")
            .Response(response, [ExtractionScriptAuthor.RunToolName, ExtractionScriptAuthor.SubmitToolName]);

        var record = Assert.Single(logs.Records);
        Assert.Equal(LogLevel.Debug, record.Level);
        Assert.Equal("Authoring session session-1 called tool browser_snapshot (harness)", record.Message);
        Assert.DoesNotContain(Sentinel, record.Everything, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuthorAsync_WithoutALoggerFactoryLogsNothingEvenWhenAnotherLoggerIsEnabled()
    {
        var unrelated = new CaptureLoggerFactory();
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, "return \"ok\";"),
            ScriptedChatClient.Says("Done."));
        var author = Author(model, new FakeRunner(_ => """{"name":"Widget"}"""), loggerFactory: null, SessionLog.None);

        var authored = await author.AuthorAsync(Url, SchemaJson.Create<Product>(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("Widget", authored.SampleData.GetProperty("name").GetString());
        Assert.Empty(unrelated.Records);
    }

    [Fact]
    public async Task AuthorAsync_EmitsNoActivitiesUnlessOpenTelemetryIsEnabledAndThenEmitsOnTheSanareSource()
    {
        var activities = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Sanare",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (activities)
                {
                    activities.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        await Succeed(enable: false);
        Assert.Empty(activities);

        await Succeed(enable: true);
        Assert.NotEmpty(activities);
        Assert.All(activities, activity => Assert.Equal("Sanare", activity.Source.Name));
        var values = activities.SelectMany(activity => activity.Tags.Select(tag => tag.Value?.ToString()).Concat(activity.Events.SelectMany(@event => @event.Tags.Select(tag => tag.Value?.ToString()))));
        Assert.DoesNotContain(values, value => value?.Contains(Sentinel, StringComparison.Ordinal) == true);

        static async Task Succeed(bool enable)
        {
            var model = new ScriptedChatClient(
                ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, $"return \"{Sentinel}\";"),
                ScriptedChatClient.Says("Done."));
            var browser = new ExternalBrowserSession(new Uri("http://127.0.0.1:1"));
            var author = new ExtractionScriptAuthor(new ChatClientAgentFactory(model), browser, new FakeRunner(_ => """{"name":"Widget"}""")) { EnableOpenTelemetry = enable };
            await author.AuthorAsync(Url, SchemaJson.Create<Product>(), cancellationToken: TestContext.Current.CancellationToken);
        }
    }

    private static ExtractionScriptAuthor Author(ScriptedChatClient model, IScriptRunner runner, ILoggerFactory? loggerFactory, SessionLog? sessions = null) =>
        new(new ChatClientAgentFactory(model), new ExternalBrowserSession(new Uri("http://127.0.0.1:1")), runner, sessions) { LoggerFactory = loggerFactory };

    private sealed class FakeRunner(Func<string, string> output) : IScriptRunner
    {
        public Task<ScriptRun> RunScriptAsync(string script, Uri url, JsonElement schema, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            RunScriptAsync(script, url, schema, null, timeout, cancellationToken);

        public Task<ScriptRun> RunScriptAsync(string script, Uri url, JsonElement schema, ScriptInputs? inputs, TimeSpan? timeout, CancellationToken cancellationToken) =>
            Task.FromResult(new ScriptRun(PlaywrightScriptRunner.Validate(output(script), schema), BrowserBackend.Scrapling));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed record LogRecord(string Category, LogLevel Level, string Message, string? SessionId, string Everything);

    private sealed class CaptureLoggerFactory : ILoggerFactory
    {
        private readonly List<LogRecord> _records = [];

        public IReadOnlyList<LogRecord> Records
        {
            get
            {
                lock (_records)
                {
                    return [.. _records];
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new CaptureLogger(categoryName, this);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private void Add(LogRecord record)
        {
            lock (_records)
            {
                _records.Add(record);
            }
        }

        private sealed class CaptureLogger(string category, CaptureLoggerFactory owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var message = formatter(state, exception);
                var values = state as IReadOnlyList<KeyValuePair<string, object?>> ?? [];
                var sessionId = values.FirstOrDefault(pair => pair.Key == "SessionId").Value as string;
                var everything = $"{message} {string.Join(' ', values.Select(pair => $"{pair.Key}={pair.Value}"))} {exception}";
                owner.Add(new LogRecord(category, logLevel, message, sessionId, everything));
            }
        }
    }
}
