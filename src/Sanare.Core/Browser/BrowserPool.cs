using System.Collections.Concurrent;
using System.Diagnostics;
using Sanare.Core.Scripting;
using Sanare.Core.Throttling;

namespace Sanare.Core.Browser;

/// <summary>
/// Hands the same running browser to sequential extractions, so each one skips the browser's start-up cost.
/// Opt in by creating a pool and passing it to <see cref="ScriptedExtractor.Pool"/> and, through
/// <see cref="CreateRunner"/>, to the extractor's script runner; without a pool every extraction launches its own browser.
/// </summary>
/// <remarks>
/// <para>
/// The pool keeps at most one browser per <see cref="BrowserBackend"/>. <see cref="LeaseAsync(CancellationToken)"/> gives it
/// to one caller at a time: a concurrent lease of the same backend waits, in order of arrival, until the browser is
/// released and then gets the same browser, so a single-seat CloakBrowser key or Camoufox's single BiDi session is never
/// asked for a second browser. Create more pools to run extractions in parallel.
/// </para>
/// <para>
/// A released browser stays open for <see cref="IdleTimeout"/> and is then closed. A browser that was disposed or has
/// crashed is closed and replaced on the next lease. <see cref="BrowserBackend.External"/> browsers are not launched by Sanare and are never
/// cached: every lease attaches anew; <see cref="BrowserBackend.Lightpanda"/> starts in milliseconds and is never cached either, so every lease starts its own process. A pool holds CloakBrowser's only seat for up to <see cref="IdleTimeout"/> after the
/// last use; <see cref="DisposeAsync"/> frees it at once.
/// </para>
/// <para>
/// Every pooled browser is paced by the one <see cref="RateLimiter"/>. Scripts keep their isolation: see the per-backend
/// table in DEVELOPMENT.md.
/// </para>
/// </remarks>
public sealed class BrowserPool : IAsyncDisposable
{
    private readonly Func<BrowserBackend?, HostRateLimiter, CancellationToken, Task<IBrowserSession>> _launch;
    private readonly Func<IBrowserSession, bool> _isAlive;
    private readonly Func<IBrowserSession, BrowserBackend> _backendOf;
    private readonly TimeProvider _time;
    private readonly Dictionary<BrowserBackend, Slot> _slots;
    private readonly SemaphoreSlim _orderedLaunch = new(1, 1);
    private readonly ConcurrentDictionary<Task, byte> _closing = [];
    private readonly Lock _lock = new();
    private int _holds;
    private bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="BrowserPool"/> class.</summary>
    /// <param name="options">The pool's configuration; the defaults of <see cref="BrowserPoolOptions"/> when omitted.</param>
    /// <exception cref="ArgumentException"><paramref name="options"/> has an empty <see cref="BrowserPoolOptions.Order"/>.</exception>
    public BrowserPool(BrowserPoolOptions? options = null)
        : this(options, launch: null, IsAlive, TimeProvider.System, BrowserLauncher.BackendOf)
    {
    }

    internal BrowserPool(
        BrowserPoolOptions? options,
        Func<BrowserBackend?, HostRateLimiter, CancellationToken, Task<IBrowserSession>>? launch,
        Func<IBrowserSession, bool> isAlive,
        TimeProvider timeProvider,
        Func<IBrowserSession, BrowserBackend> backendOf)
    {
        options ??= new BrowserPoolOptions();
        Order = [.. (options.Order ?? BrowserLauncher.DefaultOrder).Distinct()];
        if (Order.Count == 0)
        {
            throw new ArgumentException("At least one backend is required.", nameof(options));
        }

        Headless = options.Headless;
        IdleTimeout = options.IdleTimeout;
        RateLimiter = options.RateLimiter ?? new HostRateLimiter();
        _launch = launch ?? LaunchBrowserAsync;
        _isAlive = isAlive;
        _time = timeProvider;
        _backendOf = backendOf;
        _slots = Enum.GetValues<BrowserBackend>().Where(backend => backend is not (BrowserBackend.External or BrowserBackend.Lightpanda)).ToDictionary(backend => backend, _ => new Slot());
    }

    /// <summary>Gets the limiter every pooled browser is paced with.</summary>
    public HostRateLimiter RateLimiter { get; }

    /// <summary>Gets the backends the pool launches and escalates through, cheapest first.</summary>
    public IReadOnlyList<BrowserBackend> Order { get; }

    /// <summary>Gets a value indicating whether pooled browsers run without a window.</summary>
    public bool Headless { get; }

    /// <summary>Gets how long a released browser stays open before the pool closes it.</summary>
    public TimeSpan IdleTimeout { get; }

    /// <summary>
    /// Leases a browser: a live idle one of the first backend in <see cref="Order"/> that has one, otherwise the first backend
    /// that starts.
    /// </summary>
    /// <param name="cancellationToken">Cancels waiting for the browser and launching it.</param>
    /// <returns>The lease; dispose it to return the browser.</returns>
    /// <remarks>Waits, in order of arrival, while another lease holds that backend's browser.</remarks>
    /// <exception cref="ObjectDisposedException">The pool was disposed.</exception>
    /// <exception cref="AggregateException">No backend could be launched.</exception>
    public async Task<BrowserLease> LeaseAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            if (ExistingBackend() is { } existing)
            {
                return await LeaseAsync(existing, cancellationToken).ConfigureAwait(false);
            }

            await _orderedLaunch.WaitAsync(cancellationToken).ConfigureAwait(false);
            // Held until the launched browser is adopted, so a queued lease sees the slot as existing instead of launching a second browser.
            try
            {
                if (ExistingBackend() is not null)
                {
                    continue;
                }

                ThrowIfDisposed();
                var session = await _launch(null, RateLimiter, cancellationToken).ConfigureAwait(false);

                var backend = _backendOf(session);
                if (!_slots.TryGetValue(backend, out var slot))
                {
                    return Unpooled(session, backend);
                }

                try
                {
                    await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    await CloseAsync(session).ConfigureAwait(false);
                    throw;
                }

                bool adopted;
                lock (_lock)
                {
                    adopted = !_disposed && !slot.Exists;
                    if (adopted)
                    {
                        slot.Exists = true;
                        slot.Generation++;
                    }
                }

                if (adopted)
                {
                    return Leased(slot, session, backend, reused: false);
                }

                await CloseAsync(session).ConfigureAwait(false);
                slot.Gate.Release();
                ThrowIfDisposed();
            }
            finally
            {
                _orderedLaunch.Release();
            }
        }
    }

    /// <summary>Leases the browser of exactly <paramref name="backend"/>, launching it when none is running.</summary>
    /// <param name="backend">The backend to lease.</param>
    /// <param name="cancellationToken">Cancels waiting for the browser and launching it.</param>
    /// <returns>The lease; dispose it to return the browser.</returns>
    /// <remarks>Waits, in order of arrival, while another lease holds that backend's browser. A <see cref="BrowserBackend.External"/> browser is launched anew for every lease.</remarks>
    /// <exception cref="ObjectDisposedException">The pool was disposed.</exception>
    public async Task<BrowserLease> LeaseAsync(BrowserBackend backend, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (!_slots.TryGetValue(backend, out var slot))
        {
            return Unpooled(await _launch(backend, RateLimiter, cancellationToken).ConfigureAwait(false), backend);
        }

        // A browser that may have to be launched queues behind an automatic lease that is launching, so that one is adopted instead of a duplicate started.
        var ordered = false;
        while (true)
        {
            if (!ordered && !SlotExists(slot))
            {
                await _orderedLaunch.WaitAsync(cancellationToken).ConfigureAwait(false);
                ordered = true;
                if (SlotExists(slot))
                {
                    ReleaseOrdered(ref ordered);
                }
            }

            try
            {
                await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                ReleaseOrdered(ref ordered);
                throw;
            }

            // The lease ahead may have been discarded while this one waited; the gate cannot be held while waiting for the ordered launch, so release it and retry.
            if (ordered || SlotExists(slot))
            {
                break;
            }

            slot.Gate.Release();
        }

        try
        {
            IBrowserSession? idle;
            lock (_lock)
            {
                ThrowIfDisposed();
                slot.Timer?.Dispose();
                slot.Timer = null;
                slot.Generation++;
                idle = slot.Session;
                slot.Session = null;
            }

            if (idle is not null)
            {
                if (_isAlive(idle))
                {
                    return Leased(slot, idle, backend, reused: true);
                }

                await CloseAsync(idle).ConfigureAwait(false);
            }

            // Reserved before launching, so an automatic lease arriving meanwhile waits for this browser instead of launching a second one.
            lock (_lock)
            {
                slot.Exists = true;
            }

            ReleaseOrdered(ref ordered);
            IBrowserSession session;
            try
            {
                session = await _launch(backend, RateLimiter, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                lock (_lock)
                {
                    slot.Exists = false;
                }

                throw;
            }

            return Leased(slot, session, backend, reused: false);
        }
        catch
        {
            slot.Gate.Release();
            throw;
        }
        finally
        {
            ReleaseOrdered(ref ordered);
        }
    }

    private bool SlotExists(Slot slot)
    {
        lock (_lock)
        {
            return slot.Exists;
        }
    }

    private void ReleaseOrdered(ref bool ordered)
    {
        if (ordered)
        {
            ordered = false;
            _orderedLaunch.Release();
        }
    }

    /// <summary>
    /// Creates a runner that leases a browser for each script run and escalates through <see cref="Order"/> like
    /// <see cref="EscalatingScriptRunner"/>; pass it, with this pool as <see cref="ScriptedExtractor.Pool"/>, to a <see cref="ScriptedExtractor"/>.
    /// </summary>
    /// <param name="challengeDetector">Recognises a challenge page; without one nothing escalates.</param>
    /// <returns>The runner. Disposing it leaves the pool and its browsers running.</returns>
    public IScriptRunner CreateRunner(IChallengeDetector? challengeDetector = null) => EscalatingScriptRunner.For(this, challengeDetector);

    /// <summary>Closes every pooled browser, which frees CloakBrowser's seat; a browser still leased is closed when its lease is disposed.</summary>
    public async ValueTask DisposeAsync()
    {
        List<IBrowserSession> idle = [];
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var slot in _slots.Values)
            {
                slot.Timer?.Dispose();
                slot.Timer = null;
                slot.Generation++;
                if (slot.Session is { } session)
                {
                    idle.Add(session);
                    slot.Session = null;
                    slot.Exists = false;
                }
            }
        }

        foreach (var session in idle)
        {
            await CloseAsync(session).ConfigureAwait(false);
        }

        await Task.WhenAll(_closing.Keys).ConfigureAwait(false);
    }

    /// <summary>Keeps idle browsers open until the returned hold is disposed, so a batch or crawl reuses its browser whatever the time between pages.</summary>
    internal IAsyncDisposable Hold()
    {
        lock (_lock)
        {
            _holds++;
        }

        return new PoolHold(this);
    }

    private Task<IBrowserSession> LaunchBrowserAsync(BrowserBackend? backend, HostRateLimiter limiter, CancellationToken cancellationToken) =>
        backend is { } exact
            ? BrowserLauncher.LaunchAsync([exact], Headless, limiter, cancellationToken)
            : BrowserLauncher.LaunchAsync(Order, Headless, limiter, cancellationToken);

    private static bool IsAlive(IBrowserSession session) => session switch
    {
        CloakBrowserSession cloak => cloak.IsAlive,
        ScraplingBrowserSession scrapling => scrapling.IsAlive,
        CamoufoxBrowserSession camoufox => camoufox.IsAlive,
        _ => true,
    };

    private static async Task CloseAsync(IBrowserSession session)
    {
        try
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Trace.TraceWarning($"Sanare could not close a pooled browser: {exception.Message}");
        }
    }

    private BrowserBackend? ExistingBackend()
    {
        lock (_lock)
        {
            return Order.Cast<BrowserBackend?>().FirstOrDefault(backend => _slots.TryGetValue(backend!.Value, out var slot) && slot.Exists);
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

    private BrowserLease Unpooled(IBrowserSession session, BrowserBackend backend) =>
        new(session, backend, reused: false, _ => new ValueTask(CloseAsync(session)));

    private BrowserLease Leased(Slot slot, IBrowserSession session, BrowserBackend backend, bool reused) =>
        new(session, backend, reused, discard => ReleaseAsync(slot, session, discard));

    private async ValueTask ReleaseAsync(Slot slot, IBrowserSession session, bool discard)
    {
        var generation = 0;
        bool close;
        lock (_lock)
        {
            close = discard || _disposed;
            if (close)
            {
                slot.Exists = false;
            }
            else
            {
                slot.Session = session;
                generation = ++slot.Generation;
            }
        }

        if (close)
        {
            await CloseAsync(session).ConfigureAwait(false);
        }

        slot.Gate.Release();
        if (close)
        {
            return;
        }

        // Started once the gate is free: a queued lease that took it has already changed the generation.
        lock (_lock)
        {
            if (slot.Generation == generation && !_disposed && _holds == 0)
            {
                StartTimer(slot, generation);
            }
        }
    }

    // Callers hold _lock.
    private void StartTimer(Slot slot, int generation)
    {
        slot.Timer?.Dispose();
        slot.Timer = _time.CreateTimer(_ => Track(CloseIdleAsync(slot, generation)), null, IdleTimeout, Timeout.InfiniteTimeSpan);
    }

    private void Track(Task closing)
    {
        _closing[closing] = 0;
        _ = closing.ContinueWith(task => _closing.TryRemove(task, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task CloseIdleAsync(Slot slot, int generation)
    {
        // A lease holds the gate, so the browser is not idle.
        if (!slot.Gate.Wait(0))
        {
            return;
        }

        try
        {
            IBrowserSession? expired = null;
            lock (_lock)
            {
                if (slot.Generation == generation && slot.Session is { } session && _holds == 0 && !_disposed)
                {
                    expired = session;
                    slot.Session = null;
                    slot.Exists = false;
                    slot.Timer?.Dispose();
                    slot.Timer = null;
                }
            }

            if (expired is not null)
            {
                await CloseAsync(expired).ConfigureAwait(false);
            }
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    private void ReleaseHold()
    {
        lock (_lock)
        {
            if (--_holds > 0 || _disposed)
            {
                return;
            }

            foreach (var slot in _slots.Values.Where(slot => slot.Session is not null))
            {
                StartTimer(slot, ++slot.Generation);
            }
        }
    }

    private sealed class Slot
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public IBrowserSession? Session { get; set; }

        public bool Exists { get; set; }

        public int Generation { get; set; }

        public ITimer? Timer { get; set; }
    }

    private sealed class PoolHold(BrowserPool pool) : IAsyncDisposable
    {
        private int _released;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                pool.ReleaseHold();
            }

            return ValueTask.CompletedTask;
        }
    }
}
