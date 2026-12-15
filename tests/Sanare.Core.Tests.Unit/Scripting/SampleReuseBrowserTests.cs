using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Sanare.Core.Browser;
using Sanare.Core.Scripting;
using Sanare.Core.Throttling;
using Sanare.Sample;

namespace Sanare.Core.Tests.Unit.Scripting;

public sealed class SampleReuseBrowserTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"sanare-sample-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly List<BrowserBackend?> _launchAttempts = [];
    private readonly List<FakeSession> _sessions = [];
    private readonly HashSet<BrowserBackend> _unavailable = [];
    private BrowserPoolOptions? _options;
    private BrowserPool? _pool;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
    public async Task CreateAsync_WithReuseBrowserBuildsOnePoolFromTheCommandAndHandsItToEveryExtractor()
    {
        var limiter = new HostRateLimiter();
        await using var runtime = await Create(limiter, "--reuse-browser", "--headed", "--browser", "auto");

        Assert.Same(_pool, runtime.Pool);
        Assert.False(_options!.Headless);
        Assert.Same(limiter, _pool!.RateLimiter);
        Assert.Equal(BrowserLauncher.DefaultOrder, _pool.Order);
        Assert.Same(_pool, runtime.Extractor.Pool);
        Assert.Same(_pool, runtime.CreateExtractor(repair: false).Pool);
        Assert.IsType<EscalatingScriptRunner>(runtime.Runner);
        Assert.Empty(_launchAttempts);
    }

    [Fact]
    public async Task CreateAsync_WithAPinnedBrowserListStoredRunsNeverEscalateAndLaunchFallsBackLikeWithoutAPool()
    {
        _unavailable.Add(BrowserBackend.Scrapling);
        await using var runtime = await Create(limiter: null, "--reuse-browser", "--browser", "scrapling,camoufox,cloakbrowser");

        Assert.IsType<PinnedPoolRunner>(runtime.Runner);
        Assert.Equal([BrowserBackend.Scrapling, BrowserBackend.Camoufox, BrowserBackend.CloakBrowser], _pool!.Order);

        // The fake speaks BiDi, which Playwright cannot attach to: reaching that error proves the run got the first backend that starts.
        await Assert.ThrowsAsync<NotSupportedException>(() => runtime.Runner.RunScriptAsync("return 1;", new Uri("http://127.0.0.1/"), JsonDocument.Parse("{}").RootElement, cancellationToken: Ct));

        Assert.Single(_sessions);
        Assert.Equal(BrowserBackend.Camoufox, _sessions[0].Backend);
        Assert.DoesNotContain(BrowserBackend.CloakBrowser, _launchAttempts.Where(attempt => attempt is not null).Cast<BrowserBackend>());
        await AssertIdle(runtime.Pool!);
    }

    [Fact]
    public async Task DisposeAsync_ClosesThePooledBrowserAndThePoolButNeverTwice()
    {
        var runtime = await Create(limiter: null, "--reuse-browser", "--browser", "camoufox");
        var pool = runtime.Pool!;
        await using (await pool.LeaseAsync(Ct))
        {
        }

        Assert.False(_sessions[0].Disposed);

        await runtime.DisposeAsync();

        Assert.True(_sessions[0].Disposed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pool.LeaseAsync(Ct));
        Assert.Equal(1, _sessions[0].DisposeCalls);
    }

    private async Task<SampleRuntime> Create(HostRateLimiter? limiter, params string[] args)
    {
        var command = CommandLine.Parse(
            args.Contains("--store") ? args : [.. args, "--store", Path.Combine(_directory, "scripts")],
            CommandLine.CommonValues,
            [.. CommandLine.CommonFlags, "--reuse-browser"]);
        return await SampleRuntime.CreateAsync(command, limiter, Pool, Ct);
    }

    private BrowserPool Pool(BrowserPoolOptions options)
    {
        _options = options;
        _pool = new BrowserPool(
            options,
            LaunchAsync,
            session => session is FakeSession { Disposed: false },
            _time,
            session => ((FakeSession)session).Backend);
        return _pool;
    }

    private Task<IBrowserSession> LaunchAsync(BrowserBackend? backend, HostRateLimiter limiter, CancellationToken cancellationToken)
    {
        foreach (var candidate in backend is { } exact ? [exact] : _options!.Order!)
        {
            _launchAttempts.Add(candidate);
            if (_unavailable.Contains(candidate))
            {
                continue;
            }

            var session = new FakeSession(candidate);
            _sessions.Add(session);
            return Task.FromResult<IBrowserSession>(session);
        }

        return Task.FromException<IBrowserSession>(new InvalidOperationException("No backend starts."));
    }

    private static async Task AssertIdle(BrowserPool pool)
    {
        await using var lease = await pool.LeaseAsync(Ct).WaitAsync(Wait, Ct);
        Assert.True(lease.Reused);
    }

    private sealed class FakeSession(BrowserBackend backend) : IBrowserSession
    {
        public BrowserBackend Backend { get; } = backend;

        public bool Disposed { get; private set; }

        public int DisposeCalls { get; private set; }

        public BrowserProtocol Protocol => BrowserProtocol.WebDriverBiDi;

        public Uri Endpoint => new("ws://127.0.0.1:9222/session");

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            DisposeCalls++;
            return ValueTask.CompletedTask;
        }
    }
}
