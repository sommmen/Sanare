using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Sanare.Core.Agents;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Tests.Support;

namespace Sanare.Core.Tests.Unit.Scripting;

public sealed class ExtractionScriptAuthorPoolTests
{
    private static readonly Uri Url = new("http://127.0.0.1:1/product");

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly List<FakeSession> _sessions = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ReSharper disable once NotAccessedPositionalProperty.Local - read reflectively by SchemaJson
    private sealed record Product(string? Name);

    [Fact]
    public async Task AuthorAsync_ReusesOneLeasedBrowserForTheInspectorAndEveryDraftAndReleasesItOnSuccess()
    {
        await using var pool = Pool();
        var runner = new FakeRunner(_ => """{"name":"Widget"}""");
        var author = PooledAuthor(pool, runner, Submit("return 1;"), Says(), Submit("return 2;"), Says());

        await author.AuthorAsync(Url, SchemaJson.Create<Product>(), cancellationToken: Ct);
        await author.AuthorAsync(Url, SchemaJson.Create<Product>(), cancellationToken: Ct);

        Assert.Single(_sessions);
        Assert.Equal(2, runner.Sessions.Count);
        Assert.All(runner.Sessions, session => Assert.Same(_sessions[0], session));
        Assert.Equal(2, runner.Runs);
        await AssertLeaseFree(pool);
    }

    [Fact]
    public async Task AuthorAsync_ReleasesTheLeaseWhenTheAgentGivesUp()
    {
        await using var pool = Pool();
        var author = PooledAuthor(pool, new FakeRunner(_ => "{}"), ScriptedChatClient.Says("I give up."));

        await Assert.ThrowsAsync<ScriptAuthoringException>(() => author.AuthorAsync(Url, SchemaJson.Create<Product>(), cancellationToken: Ct));

        await AssertLeaseFree(pool);
    }

    [Fact]
    public async Task AuthorAsync_ReleasesTheLeaseWhenCancelled()
    {
        await using var pool = Pool();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var author = PooledAuthor(pool, new FakeRunner(_ => "{}"), _ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => author.AuthorAsync(Url, SchemaJson.Create<Product>(), cancellationToken: cts.Token));

        await AssertLeaseFree(pool);
    }

    [Fact]
    public async Task AuthorAsync_WaitsForAnotherHolderOfTheBrowserAndThenProceeds()
    {
        await using var pool = Pool();
        var held = await pool.LeaseAsync(Ct);
        var author = PooledAuthor(pool, new FakeRunner(_ => """{"name":"Widget"}"""), Submit("return 1;"), Says());

        var authoring = author.AuthorAsync(Url, SchemaJson.Create<Product>(), cancellationToken: Ct);
        await Task.Delay(100, Ct);
        Assert.False(authoring.IsCompleted);

        await held.DisposeAsync();
        await authoring.WaitAsync(Wait, Ct);
        await AssertLeaseFree(pool);
    }

    [Fact]
    public async Task AuthorAsync_CancelledWhileWaitingForTheLeaseThrowsAndLeavesTheHolderAlone()
    {
        await using var pool = Pool();
        await using var held = await pool.LeaseAsync(Ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var author = PooledAuthor(pool, new FakeRunner(_ => "{}"), Submit("return 1;"), Says());

        var authoring = author.AuthorAsync(Url, SchemaJson.Create<Product>(), cancellationToken: cts.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => authoring.WaitAsync(Wait, Ct));
        Assert.False(held.Session is FakeSession { Disposed: true });
    }

    [Fact]
    public async Task AuthorAsync_DiscardsALeaseWhoseBrowserDiedSoTheNextLeaseLaunchesAnew()
    {
        await using var pool = Pool();
        var runner = new FakeRunner(_ => throw new ScriptBrokenException(ScriptFailure.Runtime, "The browser has closed."));
        var author = PooledAuthor(pool, runner, Submit("return 1;"), Says());

        await Assert.ThrowsAsync<ScriptAuthoringException>(() => author.AuthorAsync(Url, SchemaJson.Create<Product>(), cancellationToken: Ct));

        Assert.True(_sessions[0].Disposed);
        await using var next = await pool.LeaseAsync(Ct).WaitAsync(Wait, Ct);
        Assert.Equal(2, _sessions.Count);
        Assert.False(next.Reused);
    }

    [Fact]
    public async Task AuthorAsync_KeepsTheBrowserWhenOnlyTheScriptWasBad()
    {
        await using var pool = Pool();
        var runner = new FakeRunner(_ => throw new ScriptBrokenException(ScriptFailure.Runtime, "Locator not found."));
        var author = PooledAuthor(pool, runner, Submit("return 1;"), Says());

        await Assert.ThrowsAsync<ScriptAuthoringException>(() => author.AuthorAsync(Url, SchemaJson.Create<Product>(), cancellationToken: Ct));

        Assert.False(_sessions[0].Disposed);
        await using var next = await pool.LeaseAsync(Ct).WaitAsync(Wait, Ct);
        Assert.True(next.Reused);
    }

    [Fact]
    public async Task AuthorAsync_DoesNotDisposeThePoolOrTheLeasedBrowser()
    {
        await using var pool = Pool();
        var author = PooledAuthor(pool, new FakeRunner(_ => """{"name":"Widget"}"""), Submit("return 1;"), Says());

        await author.AuthorAsync(Url, SchemaJson.Create<Product>(), cancellationToken: Ct);

        Assert.False(_sessions[0].Disposed);
    }

    [Fact]
    public async Task AuthorAsync_WithAFixedBrowserNeverTouchesAPool()
    {
        var runner = new FakeRunner(_ => """{"name":"Widget"}""");
        var browser = new ExternalBrowserSession(new Uri("http://127.0.0.1:1"));
        var author = new ExtractionScriptAuthor(new ChatClientAgentFactory(new ScriptedChatClient(Submit("return 1;"), Says())), browser, runner);

        await author.AuthorAsync(Url, SchemaJson.Create<Product>(), cancellationToken: Ct);

        Assert.Empty(runner.Sessions);
        Assert.Equal(1, runner.Runs);
    }

    private static Func<IReadOnlyList<ChatMessage>, ChatResponse> Says() => ScriptedChatClient.Says("Done.");

    private static Func<IReadOnlyList<ChatMessage>, ChatResponse> Submit(string script) =>
        ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, script);

    private static async Task AssertLeaseFree(BrowserPool pool)
    {
        await using var lease = await pool.LeaseAsync(Ct).WaitAsync(Wait, Ct);
        Assert.NotNull(lease.Session);
    }

    private BrowserPool Pool() =>
        new(
            new BrowserPoolOptions { Order = [BrowserBackend.Camoufox], IdleTimeout = TimeSpan.FromMinutes(1) },
            (_, _, _) =>
            {
                var session = new FakeSession();
                _sessions.Add(session);
                return Task.FromResult<IBrowserSession>(session);
            },
            session => session is FakeSession { Disposed: false },
            _time,
            _ => BrowserBackend.Camoufox);

    private static ExtractionScriptAuthor PooledAuthor(BrowserPool pool, FakeRunner runner, params Func<IReadOnlyList<ChatMessage>, ChatResponse>[] replies)
    {
        var model = new ScriptedChatClient(replies);
        return new ExtractionScriptAuthor(new ChatClientAgentFactory(model), pool) { RunnerFactory = runner.For };
    }

    private sealed class FakeRunner(Func<string, string> output) : IScriptRunner
    {
        public List<IBrowserSession> Sessions { get; } = [];

        public int Runs { get; private set; }

        public IScriptRunner For(IBrowserSession session)
        {
            Sessions.Add(session);
            return this;
        }

        public Task<ScriptRun> RunScriptAsync(string script, Uri url, JsonElement schema, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            RunScriptAsync(script, url, schema, null, timeout, cancellationToken);

        public Task<ScriptRun> RunScriptAsync(string script, Uri url, JsonElement schema, ScriptInputs? inputs, TimeSpan? timeout, CancellationToken cancellationToken)
        {
            Runs++;
            return Task.FromResult(new ScriptRun(PlaywrightScriptRunner.Validate(output(script), schema), BrowserBackend.Camoufox));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeSession : IBrowserSession
    {
        public bool Disposed { get; private set; }

        public BrowserProtocol Protocol => BrowserProtocol.Cdp;

        public Uri Endpoint => new("http://127.0.0.1:9222");

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
