using System.Globalization;

namespace Sanare.Core.Throttling;

/// <summary>
/// Paces requests per host: consecutive requests to one host are spaced by <see cref="RateLimitOptions.MinDelay"/> plus
/// random jitter, and a 429, 403 or 5xx response pauses the host with exponential backoff, honouring <c>Retry-After</c>.
/// Pacing (a queue of ordinary requests) and the pause (a server-requested backoff) are tracked separately.
/// A challenge page served with a 200 pauses the host the same way once it is reported through <see cref="RecordChallenge"/>,
/// and <see cref="GetStatistics(Uri)"/> reports what the limiter has admitted and blocked per host.
/// </summary>
/// <remarks>
/// Hosts are keyed by scheme-less authority (host and non-default port), so different hosts never wait on each other.
/// The limiter is thread-safe and meant to be shared by everything that talks to the same sites.
/// </remarks>
public sealed class HostRateLimiter
{
    private readonly Dictionary<string, HostState> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private readonly Random _random;

    /// <summary>Initializes a new instance of the <see cref="HostRateLimiter"/> class.</summary>
    /// <param name="options">Pacing and backoff settings; <see cref="RateLimitOptions.Default"/> when omitted.</param>
    /// <param name="timeProvider">The clock; the system clock when omitted.</param>
    /// <param name="random">The jitter source; a shared random when omitted.</param>
    public HostRateLimiter(RateLimitOptions? options = null, TimeProvider? timeProvider = null, Random? random = null)
    {
        Options = options ?? RateLimitOptions.Default;
        Options.Validate();
        _time = timeProvider ?? TimeProvider.System;
        _random = random ?? Random.Shared;
    }

    /// <summary>Gets the pacing and backoff settings.</summary>
    public RateLimitOptions Options { get; }

    /// <summary>Returns whether <paramref name="statusCode"/> means the host wants us to slow down: 429, 403 or any 5xx.</summary>
    public static bool IsThrottleStatus(int statusCode) => statusCode is 429 or 403 or >= 500 and < 600;

    /// <summary>Waits for <paramref name="url"/>'s host to allow another request, then claims that turn.</summary>
    public async Task WaitTurnAsync(Uri url, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var reservation = Reserve(url, TimeSpan.MaxValue, out var wait);
        try
        {
            await Task.Delay(wait, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Release(reservation);
            throw;
        }
    }

    /// <summary>
    /// Claims the next turn for <paramref name="url"/>'s host if it comes within <paramref name="maxWait"/>; the caller
    /// must then wait <paramref name="wait"/> before sending. Nothing is claimed when the turn is further away.
    /// </summary>
    /// <returns><see langword="true"/> when the turn was claimed.</returns>
    public bool TryReserve(Uri url, TimeSpan maxWait, out TimeSpan wait) =>
        Reserve(url, maxWait, out wait) is not null;

    /// <summary>
    /// Claims the next turn for <paramref name="url"/>'s host unless the host is paused for longer than
    /// <paramref name="maxPause"/>. The turn may sit behind any number of ordinarily paced requests; only the server-requested
    /// pause is bounded. Nothing is claimed when the pause is too long.
    /// </summary>
    /// <returns><see langword="true"/> when the turn was claimed.</returns>
    public bool TryReserveUnlessPaused(Uri url, TimeSpan maxPause, out TimeSpan wait)
    {
        var key = HostKey(url);
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (State(key).PausedUntil - now > maxPause)
            {
                wait = Pause(State(key), now);
                return false;
            }

            return Reserve(url, TimeSpan.MaxValue, out wait) is not null;
        }
    }

    /// <summary>Returns how long <paramref name="url"/>'s host is still paused by a backoff, or <see cref="TimeSpan.Zero"/>; pacing is not a pause.</summary>
    public TimeSpan Cooldown(Uri url)
    {
        var key = HostKey(url);
        lock (_gate)
        {
            return Pause(State(key), _time.GetUtcNow());
        }
    }

    /// <summary>Waits until <paramref name="url"/>'s host is no longer paused, without claiming a turn.</summary>
    public Task WaitForCooldownAsync(Uri url, CancellationToken cancellationToken = default) =>
        Task.Delay(Cooldown(url), _time, cancellationToken);

    /// <summary>
    /// Records the status of a response from <paramref name="url"/>'s host. A 429, 403 or 5xx pauses the host for an
    /// exponentially growing backoff, or for <paramref name="retryAfter"/> when the server asks for longer; any other
    /// status resets the backoff, which a following <see cref="RecordChallenge"/> takes back when the response was a challenge page.
    /// </summary>
    /// <param name="url">The URL that was requested.</param>
    /// <param name="statusCode">The HTTP status code.</param>
    /// <param name="retryAfter">The raw <c>Retry-After</c> header value, in seconds or as an HTTP date.</param>
    /// <returns>The pause applied to the host, or <see langword="null"/> when the response was not a throttle status.</returns>
    public TimeSpan? RecordResponse(Uri url, int statusCode, string? retryAfter = null)
    {
        var key = HostKey(url);
        lock (_gate)
        {
            var host = State(key);
            if (!IsThrottleStatus(statusCode))
            {
                if (host.Failures > 0)
                {
                    host.FailuresBeforeReset = host.Failures;
                    host.FailuresResetAt = _time.GetUtcNow();
                    host.Version++;
                }

                host.Failures = 0;
                return null;
            }

            host.Version++;
            host.FailuresBeforeReset = 0;
            host.ThrottleResponses[statusCode] = host.ThrottleResponses.GetValueOrDefault(statusCode) + 1;
            host.Failures++;
            return Pause(host, retryAfter);
        }
    }

    /// <summary>
    /// Records that the last response from <paramref name="url"/>'s host, whatever its status, was a challenge or
    /// interstitial page rather than content, for example a bot check served with a 200. The host is paused like after a
    /// 429, and the backoff keeps doubling: it is not reset by the 200 that <see cref="RecordResponse"/> saw for the same page.
    /// </summary>
    /// <param name="url">The URL that was requested.</param>
    /// <param name="retryAfter">The raw <c>Retry-After</c> header value of the response, if it had one.</param>
    /// <returns>The pause applied to the host.</returns>
    public TimeSpan RecordChallenge(Uri url, string? retryAfter = null) => RecordChallengeWithToken(url, retryAfter, out _);

    /// <summary>Records a challenge like <see cref="RecordChallenge"/> and returns a token that identifies it.</summary>
    /// <param name="url">The URL that was requested.</param>
    /// <param name="retryAfter">The raw <c>Retry-After</c> header value of the response, if it had one.</param>
    /// <param name="challengeToken">Identifies this challenge; pass it to <see cref="RecordEscalation"/> so only this challenge is rolled back.</param>
    /// <returns>The pause applied to the host.</returns>
    public TimeSpan RecordChallengeWithToken(Uri url, string? retryAfter, out long challengeToken)
    {
        var key = HostKey(url);
        lock (_gate)
        {
            var host = State(key);
            var now = _time.GetUtcNow();
            var pausedBefore = host.PausedUntil;
            var failuresBefore = host.Failures;
            var resetCountBefore = host.FailuresBeforeReset;
            var resetAtBefore = host.FailuresResetAt;
            host.Challenges++;
            var undoable = now - host.FailuresResetAt <= Options.MaxBackoff ? host.FailuresBeforeReset : 0;
            host.Failures = Math.Max(host.Failures, undoable) + 1;
            host.FailuresBeforeReset = 0;
            var pause = Pause(host, retryAfter);
            host.Version++;
            challengeToken = host.Version;
            host.LastChallenge = host.LastChallenge is { } pending && pending.AppliedUntil > now
                ? pending with { AppliedUntil = host.PausedUntil, Contested = true }
                : new ChallengeUndo(pausedBefore, host.PausedUntil, failuresBefore, resetCountBefore, resetAtBefore, host.Version, false);
            return pause;
        }
    }

    /// <summary>
    /// Records that the challenge last reported for <paramref name="url"/>'s host is being retried on the next, stealthier
    /// browser backend, for <see cref="HostStatistics.Escalations"/>, and takes back the pause and the backoff step that challenge
    /// added unless something else was recorded for the host since, so the retry does not wait for a pause the cheaper backend's challenge caused. A pause that was already running
    /// before the challenge, for example from a 429, stays. The challenge itself stays counted, as does the pause it applied.
    /// </summary>
    /// <param name="url">The URL of the challenge page, as <see cref="Scripting.ScriptBrokenException.ChallengeUrl"/> reports it.</param>
    /// <param name="challengeToken">
    /// The token <see cref="RecordChallengeWithToken"/> returned for the challenge being escalated, as
    /// <see cref="Scripting.ScriptBrokenException.ChallengeToken"/> reports it. Only that challenge is rolled back, so a run that
    /// escalates late never removes the pause of a challenge another run recorded since. <see langword="null"/> takes back the
    /// last challenge whichever it was.
    /// </param>
    public void RecordEscalation(Uri url, long? challengeToken = null)
    {
        var key = HostKey(url);
        lock (_gate)
        {
            var host = State(key);
            host.Escalations++;
            if (host.LastChallenge is { } challenge && (challengeToken is null || challengeToken == challenge.Version))
            {
                // Anything recorded since the challenge, including another run's challenge, belongs to someone else and stays.
                if (!challenge.Contested && host.Version == challenge.Version)
                {
                    host.PausedUntil = challenge.PausedBefore;
                    host.Failures = challenge.FailuresBefore;
                    host.FailuresBeforeReset = challenge.FailuresBeforeReset;
                    host.FailuresResetAt = challenge.FailuresResetAt;
                    host.Version++;
                }

                host.LastChallenge = null;
            }
        }
    }

    /// <summary>Records that a request to <paramref name="url"/>'s host is a retry of one that was blocked, for <see cref="HostStatistics.Retries"/>.</summary>
    public void RecordRetry(Uri url)
    {
        var key = HostKey(url);
        lock (_gate)
        {
            State(key).Retries++;
        }
    }

    /// <summary>Returns what the limiter has admitted and blocked for <paramref name="url"/>'s host.</summary>
    public HostStatistics GetStatistics(Uri url)
    {
        var key = HostKey(url);
        lock (_gate)
        {
            return _hosts.TryGetValue(key, out var host) ? Snapshot(host) : HostStatistics.Empty;
        }
    }

    /// <summary>Returns the statistics of every host the limiter has seen, keyed like the hosts are (host and non-default port).</summary>
    public IReadOnlyDictionary<string, HostStatistics> GetAllStatistics()
    {
        lock (_gate)
        {
            return _hosts.ToDictionary(pair => pair.Key, pair => Snapshot(pair.Value), StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Returns the statistics of all hosts added together.</summary>
    public HostStatistics GetTotalStatistics()
    {
        lock (_gate)
        {
            var throttled = new Dictionary<int, int>();
            foreach (var host in _hosts.Values)
            {
                foreach (var (status, count) in host.ThrottleResponses)
                {
                    throttled[status] = throttled.GetValueOrDefault(status) + count;
                }
            }

            return new HostStatistics(
                _hosts.Values.Sum(host => host.Requests),
                throttled,
                _hosts.Values.Sum(host => host.Challenges),
                _hosts.Values.Sum(host => host.Pauses),
                _hosts.Values.Sum(host => host.Retries),
                _hosts.Values.Sum(host => host.Escalations));
        }
    }

    internal static string HostKey(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.IsAbsoluteUri)
        {
            throw new ArgumentException("The URL must be absolute.", nameof(url));
        }

        return url.IsDefaultPort ? url.IdnHost : $"{url.IdnHost}:{url.Port}";
    }

    internal static TimeSpan? ParseRetryAfter(string? value, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (double.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && double.IsFinite(seconds) && seconds >= 0)
        {
            return seconds >= TimeSpan.MaxValue.TotalSeconds ? TimeSpan.MaxValue : TimeSpan.FromSeconds(seconds);
        }

        if (DateTimeOffset.TryParseExact(value.Trim(), "r", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
        {
            var delta = date - now;
            return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
        }

        return null;
    }

    private TimeSpan Pause(HostState host, string? retryAfter)
    {
        var now = _time.GetUtcNow();
        var backoff = Backoff(host.Failures) + Jitter();
        if (ParseRetryAfter(retryAfter, now) is { } requested && requested > backoff)
        {
            backoff = requested < Options.MaxBackoff ? requested : Options.MaxBackoff;
        }

        var until = now + backoff;
        if (until > host.PausedUntil)
        {
            host.PausedUntil = until;
            host.Pauses++;
        }

        return backoff;
    }

    private static HostStatistics Snapshot(HostState host) =>
        new(host.Requests, new Dictionary<int, int>(host.ThrottleResponses), host.Challenges, host.Pauses, host.Retries, host.Escalations);

    private TimeSpan Backoff(int failures)
    {
        var factor = Math.Pow(2, Math.Min(failures - 1, 20));
        var ticks = Options.BackoffBase.Ticks * factor;
        return ticks >= Options.MaxBackoff.Ticks ? Options.MaxBackoff : TimeSpan.FromTicks((long)ticks);
    }

    private TimeSpan Jitter() =>
        Options.Jitter <= TimeSpan.Zero ? TimeSpan.Zero : TimeSpan.FromTicks((long)(_random.NextDouble() * Options.Jitter.Ticks));

    private HostState State(string key)
    {
        if (!_hosts.TryGetValue(key, out var host))
        {
            host = new HostState();
            _hosts[key] = host;
        }

        return host;
    }

    private static TimeSpan Pause(HostState host, DateTimeOffset now) =>
        host.PausedUntil > now ? host.PausedUntil - now : TimeSpan.Zero;

    private Reservation? Reserve(Uri url, TimeSpan maxWait, out TimeSpan wait)
    {
        var key = HostKey(url);
        lock (_gate)
        {
            var host = State(key);
            var now = _time.GetUtcNow();
            var start = host.NextAllowed > now ? host.NextAllowed : now;
            if (host.PausedUntil > start)
            {
                start = host.PausedUntil;
            }

            wait = start - now;
            if (wait > maxWait)
            {
                return null;
            }

            var previous = host.NextAllowed;
            host.NextAllowed = start + Options.MinDelay + Jitter();
            host.Requests++;
            return new Reservation(host, previous, host.NextAllowed);
        }
    }

    // Only the newest reservation can be given back; an earlier one has later turns queued behind it.
    private void Release(Reservation? reservation)
    {
        if (reservation is null)
        {
            return;
        }

        lock (_gate)
        {
            reservation.Host.Requests--;
            if (reservation.Host.NextAllowed == reservation.Next)
            {
                reservation.Host.NextAllowed = reservation.Previous;
            }
        }
    }

    private readonly record struct ChallengeUndo(
        DateTimeOffset PausedBefore,
        DateTimeOffset AppliedUntil,
        int FailuresBefore,
        int FailuresBeforeReset,
        DateTimeOffset FailuresResetAt,
        long Version,
        bool Contested);

    private sealed record Reservation(HostState Host, DateTimeOffset Previous, DateTimeOffset Next);

    private sealed class HostState
    {
        public DateTimeOffset NextAllowed { get; set; } = DateTimeOffset.MinValue;

        public DateTimeOffset PausedUntil { get; set; } = DateTimeOffset.MinValue;

        public int Failures { get; set; }

        public int FailuresBeforeReset { get; set; }

        public DateTimeOffset FailuresResetAt { get; set; } = DateTimeOffset.MinValue;

        public int Requests { get; set; }

        public Dictionary<int, int> ThrottleResponses { get; } = [];

        public int Challenges { get; set; }

        public int Pauses { get; set; }

        public int Retries { get; set; }

        public int Escalations { get; set; }

        public long Version { get; set; }

        public ChallengeUndo? LastChallenge { get; set; }
    }
}
