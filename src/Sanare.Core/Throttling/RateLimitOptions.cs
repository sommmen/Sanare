namespace Sanare.Core.Throttling;

/// <summary>How politely <see cref="HostRateLimiter"/> treats each host.</summary>
public sealed record RateLimitOptions
{
    /// <summary>Gets the defaults: one page per host every 2 to 3 seconds, backing off from 5 seconds up to 5 minutes.</summary>
    public static RateLimitOptions Default { get; } = new();

    /// <summary>Gets the minimum time between two page requests to the same host.</summary>
    public TimeSpan MinDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Gets the upper bound of the random delay added to every pause and backoff, so requests are not periodic.</summary>
    public TimeSpan Jitter { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets the backoff after the first failed response (429, 403 or 5xx); it doubles with every consecutive failure.</summary>
    public TimeSpan BackoffBase { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets the longest exponential backoff (before jitter), which also caps a server's <c>Retry-After</c>.</summary>
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets how often <see cref="Browser.BrowserThrottle.GotoAsync"/> retries a navigation that failed with 429, 403 or 5xx.
    /// It has no effect on scripted extraction: scripts run out of process, and a throttled page ends as a throttled script failure.
    /// Each retry is counted in <see cref="HostStatistics.Retries"/>.
    /// </summary>
    public int MaxRetries { get; init; } = 4;

    /// <summary>
    /// Gets how long a browser navigation may be held while its host is paused. A navigation that would wait longer is
    /// answered locally with a 429 page instead, so the site is not hit and callers such as agent-browser do not time out.
    /// </summary>
    public TimeSpan MaxHold { get; init; } = TimeSpan.FromSeconds(20);

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MinDelay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(Jitter, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(BackoffBase, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxBackoff, BackoffBase);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxRetries);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxHold, TimeSpan.Zero);
    }
}
