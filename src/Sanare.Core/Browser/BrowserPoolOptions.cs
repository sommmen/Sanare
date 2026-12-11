using Sanare.Core.Throttling;

namespace Sanare.Core.Browser;

/// <summary>Configures a <see cref="BrowserPool"/>.</summary>
public sealed record BrowserPoolOptions
{
    /// <summary>Gets the idle timeout a pool uses by default: five minutes.</summary>
    public static TimeSpan DefaultIdleTimeout { get; } = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan MaxIdleTimeout = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    /// <summary>Gets the backends to launch and escalate through, cheapest first; <see cref="BrowserLauncher.DefaultOrder"/> when <see langword="null"/>.</summary>
    public IReadOnlyList<BrowserBackend>? Order { get; init; }

    /// <summary>Gets a value indicating whether pooled browsers run without a window; ignored for <see cref="BrowserBackend.External"/>.</summary>
    public bool Headless { get; init; } = true;

    /// <summary>Gets the limiter every pooled browser is paced with, so they share one view of each host; the pool creates one when <see langword="null"/>.</summary>
    public HostRateLimiter? RateLimiter { get; init; }

    /// <summary>Gets how long a released browser stays open waiting for the next lease before the pool closes it.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero, negative or longer than a timer supports, about 49 days.</exception>
    public TimeSpan IdleTimeout
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, MaxIdleTimeout);
            field = value;
        }
    } = DefaultIdleTimeout;
}
