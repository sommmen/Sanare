using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Sanare.Core.Agents;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Tests.Support;
using Sanare.Core.Throttling;

namespace Sanare.Core.Tests.Unit.Scripting;

public sealed class ScriptedExtractorPoolTests : IDisposable
{
    private static readonly JsonElement Schema = SchemaJson.Parse("""{"type":"object"}""");

    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(1);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"sanare-pool-{Guid.NewGuid():N}");
    private readonly List<FakeSession> _sessions = [];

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

    [Fact]
    public async Task ExtractBatchAsync_HoldsThePoolSoItsBrowserIsNotClosedBetweenPages()
    {
        await using var pool = new BrowserPool(
            new BrowserPoolOptions { Order = [BrowserBackend.Camoufox], IdleTimeout = Idle },
            (backend, _, _) =>
            {
                var session = new FakeSession();
                _sessions.Add(session);
                return Task.FromResult<IBrowserSession>(session);
            },
            _ => true,
            _time,
            _ => BrowserBackend.Camoufox);
        var pages = new[] { new Uri("https://shop.example/a"), new Uri("https://shop.example/b") };
        var store = new ScriptStore(_directory);
        foreach (var page in pages)
        {
            store.Save(page, Schema, "return \"{}\";");
        }

        var runner = new SlowRunner(pool, () => _time.Advance(Idle * 3));
        var author = new ExtractionScriptAuthor(
            new ChatClientAgentFactory(new ScriptedChatClient()),
            new ExternalBrowserSession(new Uri("http://127.0.0.1:1")),
            runner);
        var extractor = new ScriptedExtractor(author, runner, store, new ScriptHealthStore(Path.Combine(_directory, "health"))) { Pool = pool };

        var results = await extractor.ExtractBatchAsync(pages, Schema, cancellationToken: TestContext.Current.CancellationToken);

        Assert.All(results, result => Assert.True(result.Succeeded));
        Assert.Single(_sessions);
        Assert.False(_sessions[0].Disposed);
        _time.Advance(Idle);
        Assert.True(_sessions[0].Disposed);
    }

    private sealed class SlowRunner(BrowserPool pool, Action elapse) : IScriptRunner
    {
        public async Task<ScriptRun> RunScriptAsync(string script, Uri url, JsonElement schema, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            await using (await pool.LeaseAsync(BrowserBackend.Camoufox, cancellationToken))
            {
            }

            elapse();
            return new ScriptRun(SchemaJson.Parse("""{"name":"Widget"}"""), BrowserBackend.Camoufox);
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
