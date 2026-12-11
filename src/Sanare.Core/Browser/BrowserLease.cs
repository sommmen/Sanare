namespace Sanare.Core.Browser;

/// <summary>Exclusive use of a pooled browser, handed out by <see cref="BrowserPool.LeaseAsync(CancellationToken)"/>; dispose it to return the browser to the pool.</summary>
public sealed class BrowserLease : IAsyncDisposable
{
    private readonly Func<bool, ValueTask> _release;
    private volatile bool _discarded;
    private int _released;

    internal BrowserLease(IBrowserSession session, BrowserBackend backend, bool reused, Func<bool, ValueTask> release)
    {
        Session = session;
        Backend = backend;
        Reused = reused;
        _release = release;
    }

    /// <summary>Gets the leased browser; valid until the lease is disposed. Do not dispose it: the pool owns it.</summary>
    public IBrowserSession Session { get; }

    /// <summary>Gets the backend <see cref="Session"/> runs on.</summary>
    public BrowserBackend Backend { get; }

    /// <summary>Gets a value indicating whether <see cref="Session"/> was already running; <see langword="false"/> when this lease launched it.</summary>
    public bool Reused { get; }

    /// <summary>Closes the browser when the lease is released instead of returning it to the pool, for a browser that is broken.</summary>
    public void Discard() => _discarded = true;

    /// <summary>Returns the browser to the pool and starts its idle timer, or closes it after <see cref="Discard"/>.</summary>
    public ValueTask DisposeAsync() =>
        Interlocked.Exchange(ref _released, 1) == 0 ? _release(_discarded) : ValueTask.CompletedTask;
}
