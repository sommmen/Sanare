using Microsoft.Extensions.Time.Testing;
using Sanare.Core.Browser;
using Sanare.Core.Throttling;

namespace Sanare.Core.Tests.Unit.Browser;

public sealed class BrowserPoolTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly List<FakeSession> _sessions = [];
    private readonly List<HostRateLimiter> _limiters = [];
    private readonly List<bool> _previousWasDisposedAtLaunch = [];
    private Exception? _launchFailure;
    private BrowserBackend _launched = BrowserBackend.Camoufox;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private BrowserPool Pool(BrowserPoolOptions? options = null) =>
        new(
            options ?? new BrowserPoolOptions { Order = [BrowserBackend.Camoufox] },
            LaunchAsync,
            session => session is FakeSession { Alive: true, Disposed: false },
            _time,
            session => ((FakeSession)session).Backend);

    private Task<IBrowserSession> LaunchAsync(BrowserBackend? backend, HostRateLimiter limiter, CancellationToken cancellationToken)
    {
        _limiters.Add(limiter);
        _previousWasDisposedAtLaunch.Add(_sessions.Count == 0 || _sessions[^1].Disposed);
        if (_launchFailure is { } failure)
        {
            return Task.FromException<IBrowserSession>(failure);
        }

        var session = new FakeSession(backend ?? _launched);
        _sessions.Add(session);
        return Task.FromResult<IBrowserSession>(session);
    }

    [Fact]
    public async Task CreateRunner_SkipsABackendThatCannotStartAndRunsOnTheNext()
    {
        var attempts = new List<BrowserBackend?>();
        await using var pool = new BrowserPool(
            new BrowserPoolOptions { Order = [BrowserBackend.CloakBrowser, BrowserBackend.Scrapling] },
            (backend, _, _) =>
            {
                attempts.Add(backend);
                return backend == BrowserBackend.CloakBrowser
                    ? Task.FromException<IBrowserSession>(new InvalidOperationException("no license"))
                    : Task.FromResult<IBrowserSession>(new FakeSession(BrowserBackend.Scrapling));
            },
            _ => true,
            _time,
            session => ((FakeSession)session).Backend);
        var runner = pool.CreateRunner();

        // The fake speaks BiDi, which Playwright cannot attach to: reaching that error proves the run got a Scrapling browser.
        await Assert.ThrowsAsync<NotSupportedException>(() => runner.RunScriptAsync("return 1;", new Uri("http://127.0.0.1/"), System.Text.Json.JsonDocument.Parse("{}").RootElement, cancellationToken: Ct));

        Assert.Equal([BrowserBackend.CloakBrowser, BrowserBackend.Scrapling], attempts);
    }

    [Fact]
    public async Task LeaseAsync_ReusesTheSessionForSequentialLeases()
    {
        await using var pool = Pool();

        await using (var first = await pool.LeaseAsync(BrowserBackend.Camoufox, Ct))
        {
            Assert.False(first.Reused);
        }

        await using var second = await pool.LeaseAsync(BrowserBackend.Camoufox, Ct);

        Assert.True(second.Reused);
        Assert.Same(_sessions.Single(), second.Session);
        Assert.Equal(BrowserBackend.Camoufox, second.Backend);
        Assert.False(_sessions[0].Disposed);
    }

    [Fact]
    public async Task LeaseAsync_WithoutABackendLaunchesInOrderAndReusesTheSession()
    {
        _launched = BrowserBackend.Scrapling;
        await using var pool = Pool(new BrowserPoolOptions { Order = [BrowserBackend.CloakBrowser, BrowserBackend.Scrapling] });

        await using (await pool.LeaseAsync(Ct))
        {
        }

        await using var second = await pool.LeaseAsync(Ct);

        Assert.True(second.Reused);
        Assert.Equal(BrowserBackend.Scrapling, second.Backend);
        Assert.Single(_sessions);
    }

    [Fact]
    public async Task LeaseAsync_ReplacesADisposedSession()
    {
        await using var pool = Pool();
        await using (await pool.LeaseAsync(BrowserBackend.Camoufox, Ct))
        {
        }

        await _sessions[0].DisposeAsync();
        await using var second = await pool.LeaseAsync(BrowserBackend.Camoufox, Ct);

        Assert.False(second.Reused);
        Assert.Equal(2, _sessions.Count);
        Assert.Same(_sessions[1], second.Session);
    }

    [Fact]
    public async Task LeaseAsync_ReplacesACrashedSession_DisposingTheOldOneFirst()
    {
        await using var pool = Pool();
        await using (await pool.LeaseAsync(BrowserBackend.Camoufox, Ct))
        {
        }

        _sessions[0].Alive = false;
        await using var second = await pool.LeaseAsync(BrowserBackend.Camoufox, Ct);

        Assert.False(second.Reused);
        Assert.True(_sessions[0].Disposed);
        Assert.Equal([true, true], _previousWasDisposedAtLaunch);
        Assert.Same(_sessions[1], second.Session);
    }

    [Fact]
    public async Task IdleTimeout_ClosesTheIdleSession_AndTheNextLeaseLaunchesAgain()
    {
        var idle = TimeSpan.FromMinutes(2);
        await using var pool = Pool(new BrowserPoolOptions { Order = [BrowserBackend.Camoufox], IdleTimeout = idle });
        await using (await pool.LeaseAsync(BrowserBackend.Camoufox, Ct))
        {
        }

        _time.Advance(idle - TimeSpan.FromSeconds(1));
        Assert.False(_sessions[0].Disposed);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(_sessions[0].Disposed);

        await using var second = await pool.LeaseAsync(BrowserBackend.Camoufox, Ct);
        Assert.False(second.Reused);
        Assert.Equal(2, _sessions.Count);
    }

    [Fact]
    public async Task IdleTimeout_RestartsWhenTheSessionIsLeasedAgain()
    {
        var idle = TimeSpan.FromMinutes(2);
        await using var pool = Pool(new BrowserPoolOptions { Order = [BrowserBackend.Camoufox], IdleTimeout = idle });
        await using (await pool.LeaseAsync(BrowserBackend.Camoufox, Ct))
        {
        }

        _time.Advance(idle - TimeSpan.FromSeconds(1));
        await using (await pool.LeaseAsync(BrowserBackend.Camoufox, Ct))
        {
        }

        _time.Advance(idle - TimeSpan.FromSeconds(1));

        Assert.False(_sessions[0].Disposed);
    }

    [Fact]
    public async Task IdleTimeout_DoesNotCloseALeasedOrHeldSession()
    {
        var idle = TimeSpan.FromMinutes(2);
        await using var pool = Pool(new BrowserPoolOptions { Order = [BrowserBackend.Camoufox], IdleTimeout = idle });
        var lease = await pool.LeaseAsync(BrowserBackend.Camoufox, Ct);

        _time.Advance(idle * 3);
        Assert.False(_sessions[0].Disposed);

        var hold = pool.Hold();
        await lease.DisposeAsync();
        _time.Advance(idle * 3);
        Assert.False(_sessions[0].Disposed);

        await hold.DisposeAsync();
        _time.Advance(idle - TimeSpan.FromSeconds(1));
        Assert.False(_sessions[0].Disposed);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(_sessions[0].Disposed);
    }

    [Fact]
    public async Task LeaseAsync_QueuesAConcurrentLeaseUntilTheFirstIsReleased()
    {
        await using var pool = Pool();
        var first = await pool.LeaseAsync(BrowserBackend.Camoufox, Ct);

        var secondTask = pool.LeaseAsync(BrowserBackend.Camoufox, Ct);

        Assert.False(secondTask.IsCompleted);
        await first.DisposeAsync();
        await using var second = await secondTask.WaitAsync(Wait, Ct);
        Assert.Same(first.Session, second.Session);
        Assert.True(second.Reused);
        Assert.Single(_sessions);
    }

    [Fact]
    public async Task LeaseAsync_StopsWaitingWhenCancelled()
    {
        await using var pool = Pool();
        await using var first = await pool.LeaseAsync(BrowserBackend.Camoufox, Ct);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var waiting = pool.LeaseAsync(BrowserBackend.Camoufox, cancellation.Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Wait, Ct));
    }

    [Fact]
    public async Task Discard_ClosesTheSessionOnRelease()
    {
        await using var pool = Pool();
        var first = await pool.LeaseAsync(BrowserBackend.Camoufox, Ct);

        first.Discard();
        await first.DisposeAsync();

        Assert.True(_sessions[0].Disposed);
        await using var second = await pool.LeaseAsync(BrowserBackend.Camoufox, Ct);
        Assert.False(second.Reused);
        Assert.Equal(2, _sessions.Count);
    }

    [Fact]
    public async Task LaunchFailure_CachesNothing_AndDoesNotBlockTheNextLease()
    {
        await using var pool = Pool();
        _launchFailure = new InvalidOperationException("cannot start");

        await Assert.ThrowsAsync<InvalidOperationException>(() => pool.LeaseAsync(BrowserBackend.Camoufox, Ct));

        _launchFailure = null;
        await using var lease = await pool.LeaseAsync(BrowserBackend.Camoufox, Ct).WaitAsync(Wait, Ct);
        Assert.False(lease.Reused);
        Assert.Single(_sessions);
    }

    [Fact]
    public async Task DisposeAsync_ClosesPooledSessions_AndRefusesNewLeases()
    {
        var pool = Pool();
        await using (await pool.LeaseAsync(BrowserBackend.Camoufox, Ct))
        {
        }

        await pool.DisposeAsync();

        Assert.True(_sessions[0].Disposed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pool.LeaseAsync(BrowserBackend.Camoufox, Ct));
    }

    [Fact]
    public async Task DisposeAsync_ClosesALeasedSessionWhenItIsReleased()
    {
        var pool = Pool();
        var lease = await pool.LeaseAsync(BrowserBackend.Camoufox, Ct);

        await pool.DisposeAsync();
        Assert.False(_sessions[0].Disposed);
        await lease.DisposeAsync();

        Assert.True(_sessions[0].Disposed);
    }

    [Fact]
    public async Task External_IsNeverReused()
    {
        _launched = BrowserBackend.External;
        await using var pool = Pool(new BrowserPoolOptions { Order = [BrowserBackend.External] });

        await using (var first = await pool.LeaseAsync(BrowserBackend.External, Ct))
        {
            Assert.False(first.Reused);
        }

        await using var second = await pool.LeaseAsync(BrowserBackend.External, Ct);

        Assert.False(second.Reused);
        Assert.Equal(2, _sessions.Count);
        Assert.True(_sessions[0].Disposed);
        Assert.NotSame(_sessions[0], second.Session);
    }

    [Fact]
    public async Task Launch_ReceivesTheSharedRateLimiter()
    {
        var limiter = new HostRateLimiter();
        await using var pool = Pool(new BrowserPoolOptions { Order = [BrowserBackend.Camoufox, BrowserBackend.Scrapling], RateLimiter = limiter });

        await using (await pool.LeaseAsync(BrowserBackend.Camoufox, Ct))
        {
        }

        await using (await pool.LeaseAsync(BrowserBackend.Scrapling, Ct))
        {
        }

        Assert.Same(limiter, pool.RateLimiter);
        Assert.Equal([limiter, limiter], _limiters);
    }

    [Fact]
    public async Task Pool_CreatesOneRateLimiterWhenNoneIsGiven()
    {
        await using var pool = Pool();

        await using (await pool.LeaseAsync(BrowserBackend.Camoufox, Ct))
        {
        }

        Assert.NotNull(pool.RateLimiter);
        Assert.Same(pool.RateLimiter, _limiters.Single());
    }

    [Fact]
    public void Options_RejectANonPositiveIdleTimeout()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), new BrowserPoolOptions().IdleTimeout);
        Assert.Throws<ArgumentOutOfRangeException>(() => new BrowserPoolOptions { IdleTimeout = TimeSpan.Zero });
    }

    private sealed class FakeSession(BrowserBackend backend) : IBrowserSession
    {
        public BrowserBackend Backend { get; } = backend;

        public bool Alive { get; set; } = true;

        public bool Disposed { get; private set; }

        public BrowserProtocol Protocol { get; } = BrowserProtocol.WebDriverBiDi;

        public Uri Endpoint => new("http://127.0.0.1:9222");

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
