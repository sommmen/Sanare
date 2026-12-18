using System.Text.Json;
using Microsoft.Extensions.AI;
using Sanare.Core.Agents;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Tests.Support;

namespace Sanare.Core.Tests.Unit.Scripting;

public sealed class ExtractionScriptAuthorFixtureTests : IDisposable
{
    private const string Old = "return \"old\";";
    private const string Patched = "return \"patched\";";
    private const string BrokenPage = "<html><body><h1>New layout</h1></body></html>";
    private const string GoodPage = "<html><body><h1>Widget</h1></body></html>";

    private static readonly Uri Url = new("http://shop.example/product");
    private static readonly JsonElement Schema = SchemaJson.Parse("""{"type":"object","required":["name"],"properties":{"name":{"type":"string"}}}""");

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"sanare-author-fixtures-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task ExtractAsync_WhenTheScriptBreaks_KeepsTheBrokenPageReportsRedAndAcceptsAnOfflineFixWithOneLiveRun()
    {
        var runner = new PageRunner(
            live: script => script == Old ? throw new ScriptBrokenException(ScriptFailure.NoData, "no data") { PageHtml = BrokenPage } : new("""{"name":"New layout"}""", BrokenPage),
            offline: (script, html) => script == Old ? throw new ScriptBrokenException(ScriptFailure.NoData, "no data") : """{"name":"New layout"}""");
        var store = new ScriptStore(Path.Combine(_root, "scripts"));
        store.Save(Url, Schema, Old);
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(AuthorFixtures.RunOnFixtureToolName, Patched),
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, Patched),
            ScriptedChatClient.Says("Done."));
        var extractor = Extractor(model, runner, store);

        var result = await extractor.ExtractAsync(Url, Schema, TestContext.Current.CancellationToken);

        Assert.Equal(ExtractionSource.Repaired, result.Source);
        var prompt = string.Concat(model.Calls[0].Where(message => message.Role == ChatRole.User).Select(message => message.Text));
        Assert.Contains("fails on it offline too", prompt, StringComparison.Ordinal);
        var offline = FunctionResults(model, 1).Single();
        Assert.Contains("green: the break is fixed", offline, StringComparison.Ordinal);
        Assert.Equal(1, runner.LiveRuns(Patched));
        Assert.Equal(2, runner.OfflineRuns(Old) + runner.OfflineRuns(Patched));
        var fixtures = new FixtureStore(store.DefaultFixtureDirectory).List(Path.GetFileName(store.ScriptPath(Url, Schema)));
        var fixture = Assert.Single(fixtures);
        Assert.Equal("""{"name":"New layout"}""", fixture.Baseline);
    }

    [Fact]
    public async Task ExtractAsync_WhenTheBreakDoesNotReproduceOffline_SaysSoInThePrompt()
    {
        var runner = new PageRunner(
            live: script => script == Old ? throw new ScriptBrokenException(ScriptFailure.NoData, "no data") { PageHtml = BrokenPage } : new("""{"name":"x"}""", BrokenPage),
            offline: (_, _) => """{"name":"x"}""");
        var store = new ScriptStore(Path.Combine(_root, "scripts"));
        store.Save(Url, Schema, Old);
        var model = new ScriptedChatClient(ScriptedChatClient.Says("Nothing."));

        await Assert.ThrowsAsync<ScriptAuthoringException>(() => Extractor(model, runner, store).ExtractAsync(Url, Schema, TestContext.Current.CancellationToken));

        var prompt = string.Concat(model.Calls[0].Where(message => message.Role == ChatRole.User).Select(message => message.Text));
        Assert.Contains("does not fail on it offline", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExtractAsync_KeepsThePageOfASuccessfulRunWithItsOutputAsBaseline()
    {
        var runner = new PageRunner(live: _ => new("""{"name":"Widget"}""", GoodPage), offline: (_, _) => "{}");
        var store = new ScriptStore(Path.Combine(_root, "scripts"));
        store.Save(Url, Schema, Old);

        var result = await Extractor(new ScriptedChatClient(), runner, store).ExtractAsync(Url, Schema, TestContext.Current.CancellationToken);

        Assert.Equal(ExtractionSource.StoredScript, result.Source);
        var fixture = Assert.Single(new FixtureStore(store.DefaultFixtureDirectory).List(Path.GetFileName(store.ScriptPath(Url, Schema))));
        Assert.Equal("""{"name":"Widget"}""", fixture.Baseline);
    }

    [Fact]
    public async Task AuthorAsync_WithFixtures_RunsDraftsOfflineWithoutALiveRunAndKeepsTheSubmittedPageAsBaseline()
    {
        var runner = new PageRunner(live: _ => new("""{"name":"Widget"}""", GoodPage), offline: (_, _) => """{"name":"Offline"}""");
        var fixtures = Fixtures("first");
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, Patched),
            ScriptedChatClient.Says("Done."));

        var authored = await Author(model, runner).AuthorAsync(Url, Schema, null, null, null, TestContext.Current.CancellationToken, fixtures: fixtures);

        Assert.Equal("Widget", authored.SampleData.GetProperty("name").GetString());
        Assert.Equal(1, runner.LiveRuns(Patched));
        var fixture = Assert.Single(fixtures.Store.List(fixtures.ScriptFile));
        Assert.Equal("""{"name":"Widget"}""", fixture.Baseline);
    }

    [Fact]
    public async Task AuthorAsync_WithFixtures_RunScriptOnFirstDraftIsLiveAndLaterDraftsAreOffline()
    {
        var runner = new PageRunner(live: _ => new("""{"name":"Widget"}""", GoodPage), offline: (_, _) => """{"name":"Offline"}""");
        var fixtures = Fixtures("draft");
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.RunToolName, "return \"a\";"),
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.RunToolName, "return \"b\";"),
            ScriptedChatClient.Says("Done."));

        await Assert.ThrowsAsync<ScriptAuthoringException>(() => Author(model, runner).AuthorAsync(Url, Schema, null, null, null, TestContext.Current.CancellationToken, fixtures: fixtures));

        Assert.Equal(1, runner.LiveRuns("return \"a\";"));
        Assert.Equal(0, runner.LiveRuns("return \"b\";"));
        Assert.Equal(1, runner.OfflineRuns("return \"b\";"));
        Assert.Contains("holds this page", FunctionResults(model, 1).Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuthorAsync_WithFixtures_ADraftThatLeavesTheFixtureIsReportedAsBlocked()
    {
        var runner = new PageRunner(
            live: _ => new("""{"name":"Widget"}""", GoodPage),
            offline: (_, _) => throw new ScriptBrokenException(ScriptFailure.FixtureNetworkBlocked, ScriptBrokenException.FixtureNetworkBlockedMessage + ": navigated away", abortedRequests: 1));
        var fixtures = Fixtures("blocked");
        fixtures.Store.Capture(fixtures.ScriptFile, Url, GoodPage);
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(AuthorFixtures.RunOnFixtureToolName, "return \"x\";"),
            ScriptedChatClient.Says("Done."));

        await Assert.ThrowsAsync<ScriptAuthoringException>(() => Author(model, runner).AuthorAsync(Url, Schema, null, null, null, TestContext.Current.CancellationToken, fixtures: fixtures));

        Assert.StartsWith("blocked: no network in fixture mode", FunctionResults(model, 1).Single(), StringComparison.Ordinal);
        Assert.Equal(0, runner.LiveRuns("return \"x\";"));
    }

    [Fact]
    public async Task AuthorAsync_WithFixtures_DiffAgainstBaselineListsTheChangedFields()
    {
        var runner = new PageRunner(live: _ => new("{}", GoodPage), offline: (_, _) => """{"name":"New","price":null}""");
        var fixtures = Fixtures("diff");
        fixtures.Store.Capture(fixtures.ScriptFile, Url, GoodPage, """{"name":"Old","price":3}""");
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(AuthorFixtures.DiffToolName, "return \"x\";"),
            ScriptedChatClient.Says("Done."));

        await Assert.ThrowsAsync<ScriptAuthoringException>(() => Author(model, runner).AuthorAsync(Url, Schema, null, null, null, TestContext.Current.CancellationToken, fixtures: fixtures));

        var result = FunctionResults(model, 1).Single();
        Assert.Contains("/name: baseline \"Old\", draft \"New\"", result, StringComparison.Ordinal);
        Assert.Contains("/price: became null (baseline 3)", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuthorAsync_WithFixtures_CaptureFixtureCountsAsALiveRunAndTheBudgetRefusesTheNext()
    {
        var runner = new PageRunner(live: _ => new("{}", GoodPage), offline: (_, _) => "{}");
        var fixtures = Fixtures("capture");
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsToolWith(AuthorFixtures.CaptureToolName, []),
            ScriptedChatClient.CallsToolWith(AuthorFixtures.CaptureToolName, []),
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, "return \"x\";"),
            ScriptedChatClient.CallsToolWith(AuthorFixtures.CaptureToolName, []),
            ScriptedChatClient.Says("Done."));

        await Assert.ThrowsAsync<ScriptAuthoringException>(() => Author(model, runner).AuthorAsync(Url, Schema, null, null, null, TestContext.Current.CancellationToken, fixtures: fixtures));

        Assert.Equal(3, runner.AllLiveRuns);
        Assert.Equal("rejected: live run budget used", FunctionResults(model, 4).Last());
    }

    [Fact]
    public async Task AuthorAsync_ChargesOneLiveRunPerSubmitWhateverChecksItRuns()
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""");
        var inputs = new ScriptInputs(
            SchemaJson.Parse("""{"size":"S"}"""),
            SchemaJson.Parse("""{"type":"object","properties":{"size":{"enum":["S","L"]}}}"""));
        var runner = new PageRunner(live: _ => new("""{"name":"x"}""", GoodPage), offline: (_, _) => "{}");
        const string reads = """return Inputs.GetProperty("size").GetString();""";
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, reads),
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, reads),
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, reads),
            ScriptedChatClient.Says("Giving up."));

        var exception = await Assert.ThrowsAsync<ScriptAuthoringException>(() => Author(model, runner, maxLiveRuns: 2).AuthorAsync(Url, schema, null, null, null, TestContext.Current.CancellationToken, inputs: inputs));

        Assert.Equal(4, runner.AllLiveRuns);
        Assert.Contains("live run budget used", exception.LastRejection, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuthorAsync_AcceptsADecayRepairWhoseSubmitChecksThreeReferencePagesWithinTheDefaultBudget()
    {
        var runner = new PageRunner(live: _ => new("""{"name":"x"}""", GoodPage), offline: (_, _) => "{}");
        var references = new[] { "a", "b", "c" }.Select(name => new DecayedPath("$.name", $"http://shop.example/{name}")).ToList();
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, "return \"x\";"),
            ScriptedChatClient.Says("Done."));

        var authored = await Author(model, runner).AuthorAsync(Url, Schema, "decayed", Old, references, TestContext.Current.CancellationToken);

        Assert.Equal("x", authored.SampleData.GetProperty("name").GetString());
        Assert.Equal(4, runner.AllLiveRuns);
    }

    [Fact]
    public async Task AuthorAsync_WithFixtures_DoesNotMeterDraftsWhenTheBrowserCannotReplayOffline()
    {
        var runner = new PageRunner(live: _ => new("""{"name":"x"}""", GoodPage), offline: (_, _) => "{}") { OfflineSupported = false };
        var fixtures = Fixtures("unsupported");
        fixtures.Store.Capture(fixtures.ScriptFile, Url, GoodPage);
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.RunToolName, "return \"1\";"),
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.RunToolName, "return \"2\";"),
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.RunToolName, "return \"3\";"),
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.RunToolName, "return \"4\";"),
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, "return \"5\";"),
            ScriptedChatClient.Says("Done."));

        var authored = await Author(model, runner).AuthorAsync(Url, Schema, null, null, null, TestContext.Current.CancellationToken, fixtures: fixtures);

        Assert.Equal("x", authored.SampleData.GetProperty("name").GetString());
        Assert.Equal(5, runner.AllLiveRuns);
    }

    [Fact]
    public void MaxLiveRuns_RejectsLessThanOne() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExtractionScriptAuthor(new ChatClientAgentFactory(new ScriptedChatClient()), new ExternalBrowserSession(new Uri("http://127.0.0.1:1")), new PageRunner(_ => new("{}", ""), (_, _) => "{}")) { MaxLiveRuns = 0 });

    private FixtureContext Fixtures(string name) =>
        new(new FixtureStore(Path.Combine(_root, "fixtures-" + name)), "shop-example-product-1a2b3c4d5e6f.csx");

    private ScriptedExtractor Extractor(ScriptedChatClient model, PageRunner runner, ScriptStore store) =>
        new(Author(model, runner), runner, store, new ScriptHealthStore(Path.Combine(_root, "health")));

    private static ExtractionScriptAuthor Author(ScriptedChatClient model, PageRunner runner, int maxLiveRuns = 3) =>
        new(new ChatClientAgentFactory(model), new ExternalBrowserSession(new Uri("http://127.0.0.1:1")), runner) { MaxLiveRuns = maxLiveRuns };

    private static List<string?> FunctionResults(ScriptedChatClient model, int call) =>
        [.. model.Calls[call].SelectMany(message => message.Contents).OfType<FunctionResultContent>().Select(result => result.Result?.ToString())];

    private sealed class PageRunner(Func<string, PageRunner.Page> live, Func<string, string, string> offline) : IScriptRunner
    {
        public bool OfflineSupported { get; init; } = true;

        private readonly List<string> _live = [];
        private readonly List<string> _offline = [];

        public record Page(string Output, string Html);

        public int AllLiveRuns => _live.Count;

        public int LiveRuns(string script) => _live.Count(run => run == script);

        public int OfflineRuns(string script) => _offline.Count(run => run == script);

        public Task<ScriptRun> RunScriptAsync(string script, Uri url, JsonElement schema, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            RunScriptAsync(script, url, schema, null, timeout, cancellationToken);

        public Task<ScriptRun> RunScriptAsync(string script, Uri url, JsonElement schema, ScriptInputs? inputs, TimeSpan? timeout, CancellationToken cancellationToken)
        {
            _live.Add(script);
            var page = live(script);
            return Task.FromResult(new ScriptRun(PlaywrightScriptRunner.Validate(page.Output, schema), BrowserBackend.Scrapling) { PageHtml = page.Html });
        }

        public Task<FixtureRun> RunOnFixtureAsync(string script, FixtureReplay fixture, JsonElement schema, ScriptInputs? inputs, TimeSpan? timeout, CancellationToken cancellationToken)
        {
            if (!OfflineSupported)
            {
                throw new NotSupportedException("No offline replay.");
            }

            _offline.Add(script);
            return Task.FromResult(new FixtureRun(PlaywrightScriptRunner.Validate(offline(script, fixture.Html), schema), 0));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
