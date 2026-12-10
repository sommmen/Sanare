using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Sanare.Core.Agents;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Tests.Support;
using Sanare.Core.Throttling;

namespace Sanare.Core.Tests.Unit.Scripting;

public sealed class EscalatingScriptRunnerTests : IDisposable
{
    private static readonly Uri Page = new("https://shop.example/products/1");

    private static readonly JsonElement Schema = SchemaJson.Parse("""{"type":"object"}""");

    private static readonly JsonElement Data = SchemaJson.Parse("""{"name":"Widget"}""");

    private static readonly BrowserBackend[] Order = [BrowserBackend.CloakBrowser, BrowserBackend.Scrapling, BrowserBackend.Camoufox];

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly HostRateLimiter _limiter;
    private readonly Dictionary<BrowserBackend, FakeRunner> _runners = [];
    private readonly List<BrowserBackend> _created = [];
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"sanare-escalation-{Guid.NewGuid():N}");

    public EscalatingScriptRunnerTests() =>
        _limiter = new HostRateLimiter(new RateLimitOptions { Jitter = TimeSpan.Zero, MinDelay = TimeSpan.Zero }, _time);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            foreach (var file in Directory.EnumerateFiles(_directory, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_directory, recursive: true);
        }
    }

    // A fake detector reports a challenge on a backend the same way the real one does: the limiter hears of it and the run throws.
    private FakeRunner Backend(BrowserBackend backend, Func<FakeRunner, ScriptRun>? behaviour = null) =>
        _runners[backend] = new FakeRunner(backend, behaviour);

    private ScriptRun Challenged(BrowserBackend backend)
    {
        _limiter.RecordChallenge(Page);
        throw new ScriptBrokenException(ScriptFailure.Throttled, $"{backend} was challenged.", challengeUrl: Page);
    }

    private ScriptRun Served(BrowserBackend backend) => new(Data, backend);

    private EscalatingScriptRunner Runner(params BrowserBackend[] order) =>
        new(
            order,
            (backend, _) =>
            {
                _created.Add(backend);
                return Task.FromResult<IScriptRunner>(_runners.TryGetValue(backend, out var runner)
                    ? runner
                    : throw new InvalidOperationException($"{backend} is not installed."));
            },
            _limiter);

    private Task<ScriptRun> RunAsync(EscalatingScriptRunner runner) =>
        runner.RunScriptAsync("return \"{}\";", Page, Schema, cancellationToken: TestContext.Current.CancellationToken);

    [Fact]
    public async Task RunScriptAsync_RetriesAChallengedRunOnTheNextBackendAndReportsIt()
    {
        var first = Backend(BrowserBackend.CloakBrowser, runner => Challenged(runner.Backend));
        var second = Backend(BrowserBackend.Scrapling, runner => Served(runner.Backend));
        var third = Backend(BrowserBackend.Camoufox, runner => Served(runner.Backend));
        await using var runner = Runner(Order);

        var run = await RunAsync(runner);

        Assert.Equal(BrowserBackend.Scrapling, run.Backend);
        Assert.Equal("Widget", run.Data.GetProperty("name").GetString());
        Assert.Equal(1, first.Attempts);
        Assert.Equal(1, second.Attempts);
        Assert.Equal(0, third.Attempts);
        Assert.Equal([BrowserBackend.CloakBrowser, BrowserBackend.Scrapling], _created);
    }

    [Fact]
    public async Task RunScriptAsync_CountsTheEscalationAndStillCountsTheChallenge()
    {
        Backend(BrowserBackend.CloakBrowser, runner => Challenged(runner.Backend));
        Backend(BrowserBackend.Scrapling, runner => Served(runner.Backend));
        await using var runner = Runner(Order);

        await RunAsync(runner);

        var statistics = _limiter.GetStatistics(Page);
        Assert.Equal(1, statistics.Escalations);
        Assert.Equal(1, statistics.Challenges);
        Assert.Equal(1, _limiter.GetTotalStatistics().Escalations);
    }

    [Fact]
    public async Task RunScriptAsync_DoesNotMakeTheNextBackendWaitForThePauseTheChallengeCaused()
    {
        Backend(BrowserBackend.CloakBrowser, runner => Challenged(runner.Backend));
        TimeSpan? pauseWhenSecondStarts = null;
        Backend(BrowserBackend.Scrapling, runner =>
        {
            pauseWhenSecondStarts = _limiter.Cooldown(Page);
            return Served(runner.Backend);
        });
        await using var runner = Runner(Order);

        await RunAsync(runner);

        Assert.Equal(TimeSpan.Zero, pauseWhenSecondStarts);
        Assert.Equal(TimeSpan.Zero, _limiter.Cooldown(Page));
    }

    [Fact]
    public async Task RunScriptAsync_KeepsAPauseThatWasAlreadyRunningBeforeTheChallenge()
    {
        _limiter.RecordResponse(Page, 429, "30");
        Backend(BrowserBackend.CloakBrowser, runner => Challenged(runner.Backend));
        TimeSpan? pauseWhenSecondStarts = null;
        Backend(BrowserBackend.Scrapling, runner =>
        {
            pauseWhenSecondStarts = _limiter.Cooldown(Page);
            return Served(runner.Backend);
        });
        await using var runner = Runner(Order);

        await RunAsync(runner);

        Assert.Equal(TimeSpan.FromSeconds(30), pauseWhenSecondStarts);
    }

    [Fact]
    public async Task RunScriptAsync_EndsAsThrottledWhenEveryBackendIsChallengedAndTriesEachOnce()
    {
        var runners = Order.Select(backend => Backend(backend, runner => Challenged(runner.Backend))).ToList();
        await using var runner = Runner(Order);

        var exception = await Assert.ThrowsAsync<ScriptBrokenException>(() => RunAsync(runner));

        Assert.Equal(ScriptFailure.Throttled, exception.Failure);
        Assert.True(exception.Challenged);
        Assert.Contains("CloakBrowser, Scrapling, Camoufox", exception.Message, StringComparison.Ordinal);
        Assert.All(runners, fake => Assert.Equal(1, fake.Attempts));
        Assert.Equal(2, _limiter.GetStatistics(Page).Escalations);
        Assert.Equal(3, _limiter.GetStatistics(Page).Challenges);
        Assert.True(_limiter.Cooldown(Page) > TimeSpan.Zero);
    }

    [Fact]
    public async Task RunScriptAsync_DoesNotEscalateAChallengeOnTheOnlyBackend()
    {
        var only = Backend(BrowserBackend.Scrapling, runner => Challenged(runner.Backend));
        await using var runner = Runner(BrowserBackend.Scrapling);

        var exception = await Assert.ThrowsAsync<ScriptBrokenException>(() => RunAsync(runner));

        Assert.Equal(ScriptFailure.Throttled, exception.Failure);
        Assert.Equal(1, only.Attempts);
        Assert.Equal(0, _limiter.GetStatistics(Page).Escalations);
    }

    [Theory]
    [InlineData(ScriptFailure.Throttled)]
    [InlineData(ScriptFailure.Runtime)]
    [InlineData(ScriptFailure.NoData)]
    [InlineData(ScriptFailure.Timeout)]
    public async Task RunScriptAsync_OnlyEscalatesAChallengePage(ScriptFailure failure)
    {
        var first = Backend(BrowserBackend.CloakBrowser, _ => throw new ScriptBrokenException(failure, "not a challenge page"));
        var second = Backend(BrowserBackend.Scrapling, runner => Served(runner.Backend));
        await using var runner = Runner(Order);

        var exception = await Assert.ThrowsAsync<ScriptBrokenException>(() => RunAsync(runner));

        Assert.Equal(failure, exception.Failure);
        Assert.Equal(1, first.Attempts);
        Assert.Equal(0, second.Attempts);
        Assert.Equal(0, _limiter.GetStatistics(Page).Escalations);
    }

    [Fact]
    public async Task RunScriptAsync_SkipsABackendThatCannotStart()
    {
        Backend(BrowserBackend.CloakBrowser, runner => Challenged(runner.Backend));
        var third = Backend(BrowserBackend.Camoufox, runner => Served(runner.Backend));
        await using var runner = Runner(Order);

        var run = await RunAsync(runner);

        Assert.Equal(BrowserBackend.Camoufox, run.Backend);
        Assert.Equal(1, third.Attempts);
        Assert.Equal(1, _limiter.GetStatistics(Page).Escalations);
    }

    [Fact]
    public async Task RunScriptAsync_ReportsTheChallengeWhenTheNextBackendsCannotStart()
    {
        Backend(BrowserBackend.CloakBrowser, runner => Challenged(runner.Backend));
        await using var runner = Runner(Order);

        var exception = await Assert.ThrowsAsync<ScriptBrokenException>(() => RunAsync(runner));

        Assert.Equal(ScriptFailure.Throttled, exception.Failure);
        Assert.Equal(0, _limiter.GetStatistics(Page).Escalations);
    }

    [Fact]
    public async Task RunScriptAsync_ReusesTheBrowserOfABackendAcrossRuns()
    {
        var first = Backend(BrowserBackend.CloakBrowser, runner => Challenged(runner.Backend));
        Backend(BrowserBackend.Scrapling, runner => Served(runner.Backend));
        await using var runner = Runner(Order);

        await RunAsync(runner);
        await RunAsync(runner);

        Assert.Equal(2, first.Attempts);
        Assert.Equal([BrowserBackend.CloakBrowser, BrowserBackend.Scrapling], _created);
    }

    [Fact]
    public async Task DisposeAsync_DisposesTheRunnersItStarted()
    {
        var first = Backend(BrowserBackend.CloakBrowser, runner => Challenged(runner.Backend));
        var second = Backend(BrowserBackend.Scrapling, runner => Served(runner.Backend));
        var third = Backend(BrowserBackend.Camoufox, runner => Served(runner.Backend));
        var runner = Runner(Order);
        await RunAsync(runner);

        await runner.DisposeAsync();

        Assert.True(first.Disposed);
        Assert.True(second.Disposed);
        Assert.False(third.Disposed);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData(" AUTO ", true)]
    [InlineData("auto", true)]
    [InlineData("camoufox", false)]
    [InlineData("cloakbrowser,scrapling", false)]
    public void IsAutomatic_IsFalseForAnExplicitChoice(string? value, bool automatic) =>
        Assert.Equal(automatic, BrowserLauncher.IsAutomatic(value));

    [Fact]
    public void EscalationOrder_StartsAtTheLaunchedBackendAndNeverGoesBack()
    {
        Assert.Equal([BrowserBackend.Scrapling, BrowserBackend.Camoufox], BrowserLauncher.EscalationOrder(BrowserBackend.Scrapling, Order));
        Assert.Equal([BrowserBackend.External], BrowserLauncher.EscalationOrder(BrowserBackend.External, Order));
    }

    [Fact]
    public async Task ScriptedExtractor_ReportsTheBackendThatServedAStoredRun()
    {
        Backend(BrowserBackend.CloakBrowser, runner => Challenged(runner.Backend));
        Backend(BrowserBackend.Scrapling, runner => Served(runner.Backend));
        await using var runner = Runner(Order);
        var store = new ScriptStore(_directory);
        store.Save(Page, Schema, "return \"{}\";");
        var author = new ExtractionScriptAuthor(
            new ChatClientAgentFactory(new ScriptedChatClient()),
            new ExternalBrowserSession(new Uri("http://127.0.0.1:1")),
            runner);
        var extractor = new ScriptedExtractor(author, runner, store, new ScriptHealthStore(Path.Combine(_directory, "health")));

        var extraction = await extractor.ExtractAsync(Page, Schema, TestContext.Current.CancellationToken);

        Assert.Equal(ExtractionSource.StoredScript, extraction.Source);
        Assert.Equal(BrowserBackend.Scrapling, extraction.Backend);
    }

    [Fact]
    public async Task AuthorAsync_ReportsTheBackendThatServedTheAcceptedScript()
    {
        Backend(BrowserBackend.CloakBrowser, runner => Challenged(runner.Backend));
        Backend(BrowserBackend.Scrapling, runner => Served(runner.Backend));
        await using var runner = Runner(Order);
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, "return \"{}\";"),
            ScriptedChatClient.Says("Done."));
        var author = new ExtractionScriptAuthor(new ChatClientAgentFactory(model), new ExternalBrowserSession(new Uri("http://127.0.0.1:1")), runner);

        var authored = await author.AuthorAsync(Page, Schema, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(BrowserBackend.Scrapling, authored.Backend);
    }

    private sealed class FakeRunner(BrowserBackend backend, Func<FakeRunner, ScriptRun>? behaviour) : IScriptRunner
    {
        public BrowserBackend Backend { get; } = backend;

        public int Attempts { get; private set; }

        public bool Disposed { get; private set; }

        public Task<ScriptRun> RunScriptAsync(string script, Uri url, JsonElement schema, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            Attempts++;
            return Task.FromResult(behaviour!(this));
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
