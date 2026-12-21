using System.Text.Json;
using Sanare.Core.Browser;
using Sanare.Core.Throttling;

namespace Sanare.Core.Scripting;

/// <summary>
/// Runs a script on the first backend of an ordered list and, when the page answers with a challenge or interstitial that an
/// <see cref="IChallengeDetector"/> recognised, runs the same script once on the next, stealthier backend.
/// </summary>
/// <remarks>
/// <para>
/// Only a challenge escalates, with one exception: <see cref="BrowserBackend.Lightpanda"/>, which has no rendering engine, also
/// escalates when the script fails there with a script error, a timeout or bad or empty output, because a real browser may render
/// the page it could not. On any other backend a 429, 403 or 5xx status, a script error, a timeout and bad output end the run as
/// they would without escalation, because another browser would meet the same thing. Each backend is tried at most once per run, in
/// order, so a run costs at most one escalation step per backend and never loops; when the last backend is challenged
/// too, the run ends as <see cref="ScriptFailure.Throttled"/>. A backend that cannot be started is skipped.
/// </para>
/// <para>
/// A challenge pauses its host in the shared <see cref="HostRateLimiter"/> like a 429. That pause belongs to the cheaper
/// backend's challenge, so before the next backend runs the escalation is recorded with
/// <see cref="HostRateLimiter.RecordEscalation"/>: the challenge stays counted, the escalation is counted in
/// <see cref="HostStatistics.Escalations"/>, and the pause and backoff step the challenge added are taken back. A pause that
/// was already running, for example after a 429, is kept. Pacing between requests to the host still applies. The final
/// backend's challenge pauses the host as usual.
/// </para>
/// <para>
/// Every run starts again on the first backend, so a site that always challenges it costs one extra run each time.
/// Browsers are started on first use and kept until the runner is disposed.
/// </para>
/// </remarks>
public sealed class EscalatingScriptRunner : IScriptRunner
{
    private readonly IReadOnlyList<BrowserBackend> _order;
    private readonly Func<BrowserBackend, CancellationToken, Task<IScriptRunner>> _create;
    private readonly HostRateLimiter? _limiter;
    private readonly Func<BrowserBackend, CancellationToken, Task>? _ensureAvailable;
    private readonly Dictionary<BrowserBackend, IScriptRunner> _runners = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="EscalatingScriptRunner"/> class.</summary>
    /// <param name="order">The backends to try, cheapest first; a repeated backend is tried once.</param>
    /// <param name="create">Starts the runner of a backend on first use, or throws when it cannot start; the runner is disposed with this one.</param>
    /// <param name="limiter">The limiter the browsers share, whose pause a challenge is taken back from when the run escalates; <see langword="null"/> when none is shared.</param>
    public EscalatingScriptRunner(
        IReadOnlyList<BrowserBackend> order,
        Func<BrowserBackend, CancellationToken, Task<IScriptRunner>> create,
        HostRateLimiter? limiter = null)
        : this(order, create, limiter, ensureAvailable: null)
    {
    }

    private EscalatingScriptRunner(
        IReadOnlyList<BrowserBackend> order,
        Func<BrowserBackend, CancellationToken, Task<IScriptRunner>> create,
        HostRateLimiter? limiter,
        Func<BrowserBackend, CancellationToken, Task>? ensureAvailable)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(create);
        _order = [.. order.Distinct()];
        if (_order.Count == 0)
        {
            throw new ArgumentException("At least one backend is required.", nameof(order));
        }

        _create = create;
        _limiter = limiter;
        _ensureAvailable = ensureAvailable;
    }

    /// <summary>
    /// Creates a runner whose first backend is the already launched <paramref name="browser"/>, which the caller keeps owning, and
    /// whose later backends are launched on demand with <paramref name="limiter"/>.
    /// </summary>
    /// <param name="browser">The launched browser; its backend is where <paramref name="order"/> is entered.</param>
    /// <param name="order">The backend order the browser was launched from; only the backends from <paramref name="browser"/>'s on are used.</param>
    /// <param name="headless">Whether the browsers started later run without a window.</param>
    /// <param name="limiter">The limiter <paramref name="browser"/> is paced with, shared with the later ones.</param>
    /// <param name="challengeDetector">Recognises a challenge page; without one nothing escalates.</param>
    public static EscalatingScriptRunner For(
        IBrowserSession browser,
        IReadOnlyList<BrowserBackend> order,
        bool headless,
        HostRateLimiter? limiter,
        IChallengeDetector? challengeDetector)
    {
        ArgumentNullException.ThrowIfNull(browser);
        var first = BrowserLauncher.BackendOf(browser);
        var firstRunner = new PlaywrightScriptRunner(browser, challengeDetector, limiter);
        limiter = firstRunner.RateLimiter;
        return new EscalatingScriptRunner(
            BrowserLauncher.EscalationOrder(first, order),
            async (backend, cancellationToken) => backend == first
                ? firstRunner
                : await LaunchedAsync(backend, headless, limiter, challengeDetector, cancellationToken).ConfigureAwait(false),
            limiter);
    }

    /// <summary>Creates a runner over <paramref name="pool"/>: each run leases the browser of a backend from the pool and returns it afterwards, escalating through <see cref="BrowserPool.Order"/>.</summary>
    /// <param name="pool">The pool whose browsers run the scripts; it stays owned by the caller.</param>
    /// <param name="challengeDetector">Recognises a challenge page; without one nothing escalates.</param>
    public static EscalatingScriptRunner For(BrowserPool pool, IChallengeDetector? challengeDetector)
    {
        ArgumentNullException.ThrowIfNull(pool);
        return new EscalatingScriptRunner(
            pool.Order,
            (backend, _) => Task.FromResult<IScriptRunner>(new PooledScriptRunner(pool, backend, challengeDetector)),
            pool.RateLimiter,
            async (backend, cancellationToken) => await (await pool.LeaseAsync(backend, cancellationToken).ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false));
    }

    /// <inheritdoc />
    public Task<ScriptRun> RunScriptAsync(
        string script,
        Uri url,
        JsonElement schema,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        RunScriptAsync(script, url, schema, null, timeout, cancellationToken);

    /// <inheritdoc />
    public async Task<ScriptRun> RunScriptAsync(
        string script,
        Uri url,
        JsonElement schema,
        ScriptInputs? inputs,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(url);
        inputs?.Validate();

        var failures = new List<Exception>();
        ScriptBrokenException? challenge = null;
        ScriptBrokenException? lightpandaFailure = null;
        var challenged = new List<BrowserBackend>();
        var escalationRecorded = false;
        for (var position = 0; position < _order.Count; position++)
        {
            var backend = _order[position];
            IScriptRunner runner;
            try
            {
                runner = await RunnerAsync(backend, cancellationToken).ConfigureAwait(false);
                if (challenge is not null && _ensureAvailable is not null)
                {
                    // A pooled runner launches inside the run; confirm the browser starts before the challenge's pause is taken back.
                    await _ensureAvailable(backend, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (!Volatile.Read(ref _disposed) && (exception is not ObjectDisposedException || _ensureAvailable is null) && (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
            {
                failures.Add(new InvalidOperationException($"{backend} failed: {exception.Message}", exception));
                continue;
            }

            if (challenge?.ChallengeUrl is { } challengeUrl && !escalationRecorded)
            {
                _limiter?.RecordEscalation(challengeUrl, challenge.ChallengeToken);
                escalationRecorded = true;
            }

            var previous = challenge;
            challenge = null;
            try
            {
                return await runner.RunScriptAsync(script, url, schema, inputs, timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (PooledScriptRunner.BackendUnavailableException exception) when (!cancellationToken.IsCancellationRequested)
            {
                failures.Add(new InvalidOperationException($"{backend} failed: {exception.InnerException?.Message}", exception.InnerException));
                challenge = previous;
            }
            catch (ScriptBrokenException exception) when (exception.Challenged)
            {
                challenge = exception;
                escalationRecorded = false;
                challenged.Add(backend);
            }
            catch (ScriptBrokenException exception) when (EscalatesFromLightpanda(backend, exception) && position < _order.Count - 1)
            {
                lightpandaFailure = exception;
                challenge = previous;
            }
        }

        if (challenge is null && lightpandaFailure is not null)
        {
            // No later backend could run, so the page's own failure is the answer, not a list of skipped backends.
            throw lightpandaFailure;
        }

        if (challenge is not null)
        {
            throw challenged.Count == 1 && failures.Count == 0
                ? challenge
                : new ScriptBrokenException(
                    ScriptFailure.Throttled,
                    $"{(failures.Count == 0 ? "Every browser backend was" : "Every browser backend that could run was")} challenged ({string.Join(", ", challenged)}); the last said: {challenge.Message}",
                    challenge,
                    challenge.ChallengeUrl,
                    challenge.ChallengeToken);
        }

        throw new AggregateException($"No browser backend could run the script (tried {string.Join(", ", _order)}).", failures);
    }

    /// <summary>Runs the script on the first backend that can replay a fixture, which needs a Chromium over CDP; nothing escalates, because a replay meets no challenge.</summary>
    /// <inheritdoc cref="IScriptRunner.RunOnFixtureAsync"/>
    public async Task<FixtureRun> RunOnFixtureAsync(
        string script,
        FixtureReplay fixture,
        JsonElement schema,
        ScriptInputs? inputs,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        var skipped = new List<string>();
        var failures = new List<Exception>();
        foreach (var backend in _order)
        {
            IScriptRunner runner;
            try
            {
                runner = await RunnerAsync(backend, cancellationToken).ConfigureAwait(false);
                return await runner.RunOnFixtureAsync(script, fixture, schema, inputs, timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is NotSupportedException or PooledScriptRunner.BackendUnavailableException || (exception is not OperationCanceledException and not ScriptBrokenException and not ArgumentException and not ObjectDisposedException && !cancellationToken.IsCancellationRequested))
            {
                skipped.Add($"{backend}: {exception.Message}");
                failures.Add(exception);
            }
        }

        throw new NotSupportedException(
            $"No browser backend could replay a fixture ({string.Join("; ", skipped)}).",
            failures.Count == 0 ? null : new AggregateException(failures));
    }

    /// <summary>Disposes the runners this one started.</summary>
    public async ValueTask DisposeAsync()
    {
        IScriptRunner[] runners;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            runners = [.. _runners.Values];
            _runners.Clear();
        }
        finally
        {
            _gate.Release();
        }

        List<Exception>? failures = null;
        foreach (var runner in runners)
        {
            try
            {
                await runner.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        if (failures is not null)
        {
            throw new AggregateException(failures);
        }
    }

    // Lightpanda has no rendering engine, so a page that needs one breaks the script or leaves its fields empty. Another browser
    // may well render it; a compile error, a plain 429, 403 or 5xx and a challenge handled above would end the same way anywhere.
    internal static bool EscalatesFromLightpanda(BrowserBackend backend, ScriptBrokenException exception) =>
        backend == BrowserBackend.Lightpanda
        && exception is { Challenged: false, Failure: ScriptFailure.Runtime or ScriptFailure.Timeout or ScriptFailure.InvalidOutput or ScriptFailure.NoData or ScriptFailure.RequiredFieldEmpty };

    private static async Task<IScriptRunner> LaunchedAsync(
        BrowserBackend backend,
        bool headless,
        HostRateLimiter? limiter,
        IChallengeDetector? challengeDetector,
        CancellationToken cancellationToken)
    {
        var browser = await BrowserLauncher.LaunchAsync(backend, headless, limiter, cancellationToken).ConfigureAwait(false);
        return new OwningRunner(browser, new PlaywrightScriptRunner(browser, challengeDetector, limiter));
    }

    private async Task<IScriptRunner> RunnerAsync(BrowserBackend backend, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_runners.TryGetValue(backend, out var runner))
            {
                runner = await _create(backend, cancellationToken).ConfigureAwait(false);
                _runners[backend] = runner;
            }

            return runner;
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed class OwningRunner(IBrowserSession browser, IScriptRunner runner) : IScriptRunner
    {
        public Task<ScriptRun> RunScriptAsync(string script, Uri url, JsonElement schema, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            runner.RunScriptAsync(script, url, schema, timeout, cancellationToken);

        public Task<ScriptRun> RunScriptAsync(string script, Uri url, JsonElement schema, ScriptInputs? inputs, TimeSpan? timeout, CancellationToken cancellationToken) =>
            runner.RunScriptAsync(script, url, schema, inputs, timeout, cancellationToken);

        public Task<FixtureRun> RunOnFixtureAsync(string script, FixtureReplay fixture, JsonElement schema, ScriptInputs? inputs, TimeSpan? timeout, CancellationToken cancellationToken) =>
            runner.RunOnFixtureAsync(script, fixture, schema, inputs, timeout, cancellationToken);

        public async ValueTask DisposeAsync()
        {
            await runner.DisposeAsync().ConfigureAwait(false);
            await browser.DisposeAsync().ConfigureAwait(false);
        }
    }
}
