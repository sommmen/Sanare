using Sanare.Core.Throttling;

namespace Sanare.Core.Browser;

/// <summary>A browser that can back an <see cref="IBrowserSession"/>.</summary>
public enum BrowserBackend
{
    /// <summary>CloakBrowser (stealth Chromium); needs <c>CLOAKBROWSER_LICENSE_KEY</c>. See <see cref="CloakBrowserSession"/>.</summary>
    CloakBrowser,

    /// <summary>Scrapling's Patchright Chromium. See <see cref="ScraplingBrowserSession"/>.</summary>
    Scrapling,

    /// <summary>Camoufox (stealth Firefox). See <see cref="CamoufoxBrowserSession"/>.</summary>
    Camoufox,

    /// <summary>An already running browser at <c>SANARE_BROWSER_ENDPOINT</c>. See <see cref="ExternalBrowserSession"/>.</summary>
    External,

    /// <summary>Lightpanda, a fast headless browser without a rendering engine or stealth; opt-in, never part of <see cref="BrowserLauncher.DefaultOrder"/>. See <see cref="LightpandaBrowserSession"/>.</summary>
    Lightpanda,
}

/// <summary>Launches a browser from an ordered list of backends, falling back to the next when one cannot start.</summary>
public static class BrowserLauncher
{
    /// <summary>
    /// The environment variable holding a comma-separated backend order such as <c>camoufox,scrapling</c>, or
    /// <c>auto</c> (the default) for <see cref="DefaultOrder"/>.
    /// </summary>
    public const string BackendVariable = "SANARE_BROWSER";

    /// <summary>The environment variable CloakBrowser reads its license key from.</summary>
    public const string CloakBrowserLicenseVariable = "CLOAKBROWSER_LICENSE_KEY";

    /// <summary>Gets how long <see cref="LaunchAsync(IReadOnlyList{BrowserBackend}?, bool, CancellationToken)"/> keeps retrying while CloakBrowser's only session seat is taken and nothing else launches.</summary>
    public static TimeSpan SeatRetryTimeout { get; } = TimeSpan.FromSeconds(45);

    private static TimeSpan SeatRetryInterval { get; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets the order <c>auto</c> stands for: CloakBrowser, then Scrapling, then Camoufox. Lightpanda is opt-in and never part of it.</summary>
    public static IReadOnlyList<BrowserBackend> DefaultOrder { get; } =
        [BrowserBackend.CloakBrowser, BrowserBackend.Scrapling, BrowserBackend.Camoufox];

    /// <summary>Reads the backend order from <c>SANARE_BROWSER</c>.</summary>
    /// <exception cref="InvalidOperationException">The variable names an unknown backend.</exception>
    public static IReadOnlyList<BrowserBackend> OrderFromEnvironment() => ParseOrder(Environment.GetEnvironmentVariable(BackendVariable));

    /// <summary>Launches the first backend in <paramref name="order"/> that starts.</summary>
    /// <param name="order">Backends to try in turn; <see cref="DefaultOrder"/> when omitted.</param>
    /// <param name="headless">Whether to run without a window; ignored for <see cref="BrowserBackend.External"/>.</param>
    /// <param name="cancellationToken">Cancels the launch.</param>
    /// <remarks>
    /// CloakBrowser is skipped without <c>CLOAKBROWSER_LICENSE_KEY</c> and External without <c>SANARE_BROWSER_ENDPOINT</c>,
    /// so a free CloakBrowser key whose single session is taken, or a missing install, falls through to the next backend.
    /// When every backend failed and CloakBrowser's failure was a taken session seat, which a browser that has just closed
    /// still holds for a moment, the whole order is tried again for up to <see cref="SeatRetryTimeout"/>.
    /// </remarks>
    /// <exception cref="AggregateException">No backend could be launched; holds each backend's failure.</exception>
    public static Task<IBrowserSession> LaunchAsync(
        IReadOnlyList<BrowserBackend>? order = null,
        bool headless = true,
        CancellationToken cancellationToken = default) =>
        LaunchAsync(order, headless, rateLimiter: null, cancellationToken);

    /// <summary>Launches the first backend in <paramref name="order"/> that starts, pacing its page requests with <paramref name="rateLimiter"/>.</summary>
    /// <param name="order">Backends to try in turn; <see cref="DefaultOrder"/> when omitted.</param>
    /// <param name="headless">Whether to run without a window; ignored for <see cref="BrowserBackend.External"/>.</param>
    /// <param name="rateLimiter">Paces and backs off the launched browser's requests per host, so one limiter can be shared by several browsers; a limiter with <see cref="RateLimitOptions.Default"/> when <see langword="null"/>. Not applied to <see cref="BrowserBackend.External"/>, which is not launched by Sanare.</param>
    /// <param name="cancellationToken">Cancels the launch.</param>
    /// <remarks>Skips backends and retries a taken CloakBrowser seat exactly as <see cref="LaunchAsync(IReadOnlyList{BrowserBackend}?, bool, CancellationToken)"/> does.</remarks>
    /// <exception cref="AggregateException">No backend could be launched; holds each backend's failure.</exception>
    public static Task<IBrowserSession> LaunchAsync(
        IReadOnlyList<BrowserBackend>? order,
        bool headless,
        HostRateLimiter? rateLimiter,
        CancellationToken cancellationToken = default) =>
        LaunchAsync(
            order,
            headless,
            rateLimiter,
            LaunchInOrderAsync,
            SeatRetryTimeout,
            SeatRetryInterval,
            cancellationToken);

    internal static async Task<IBrowserSession> LaunchAsync(
        IReadOnlyList<BrowserBackend>? order,
        bool headless,
        HostRateLimiter? rateLimiter,
        Func<BrowserBackend, bool, HostRateLimiter?, CancellationToken, Task<IBrowserSession>> launch,
        TimeSpan seatRetryTimeout,
        TimeSpan seatRetryInterval,
        CancellationToken cancellationToken,
        TimeProvider? timeProvider = null)
    {
        timeProvider ??= TimeProvider.System;
        order ??= DefaultOrder;
        if (order.Count == 0)
        {
            throw new ArgumentException("At least one backend is required.", nameof(order));
        }

        var started = timeProvider.GetTimestamp();
        while (true)
        {
            var failures = new List<Exception>();
            foreach (var backend in order)
            {
                if (SkipReason(backend) is { } reason)
                {
                    failures.Add(new InvalidOperationException($"{backend} skipped: {reason}"));
                    continue;
                }

                try
                {
                    return await launch(backend, headless, rateLimiter, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    failures.Add(new InvalidOperationException($"{backend} failed: {exception.Message}", exception));
                }
            }

            var remaining = seatRetryTimeout - timeProvider.GetElapsedTime(started);
            if (!failures.Any(IsSeatTaken) || remaining <= TimeSpan.Zero)
            {
                throw new AggregateException($"No browser backend could be launched (tried {string.Join(", ", order)}).", failures);
            }

            await Task.Delay(remaining < seatRetryInterval ? remaining : seatRetryInterval, timeProvider, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Returns the backend <paramref name="session"/> runs on; <see cref="BrowserBackend.External"/> for any browser Sanare did not launch.</summary>
    public static BrowserBackend BackendOf(IBrowserSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session switch
        {
            CloakBrowserSession => BrowserBackend.CloakBrowser,
            ScraplingBrowserSession => BrowserBackend.Scrapling,
            CamoufoxBrowserSession => BrowserBackend.Camoufox,
            LightpandaBrowserSession => BrowserBackend.Lightpanda,
            _ => BrowserBackend.External,
        };
    }

    /// <summary>Returns whether <paramref name="value"/>, a <c>SANARE_BROWSER</c> or <c>--browser</c> value, leaves the backend to Sanare: unset, blank or <c>auto</c>.</summary>
    /// <remarks>Any other value is an explicit choice, which a failing page is never escalated away from; see <see cref="Scripting.EscalatingScriptRunner"/>.</remarks>
    public static bool IsAutomatic(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase);

    /// <summary>Launches exactly <paramref name="backend"/> and paces its page requests with <paramref name="rateLimiter"/>, without fallback.</summary>
    /// <param name="backend">The backend to launch.</param>
    /// <param name="headless">Whether to run without a window; ignored for <see cref="BrowserBackend.External"/>.</param>
    /// <param name="rateLimiter">Paces and backs off the browser's requests per host; a limiter with <see cref="RateLimitOptions.Default"/> when <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the launch.</param>
    public static Task<IBrowserSession> LaunchAsync(BrowserBackend backend, bool headless, HostRateLimiter? rateLimiter, CancellationToken cancellationToken = default) =>
        LaunchAsync(backend, headless, rateLimiter, seatRetryTimeout: null, cancellationToken);

    // The backends from the launched one onward, so escalation only ever moves to a stealthier backend than the one running.
    internal static IReadOnlyList<BrowserBackend> EscalationOrder(BrowserBackend launched, IReadOnlyList<BrowserBackend> order)
    {
        var index = order.ToList().IndexOf(launched);
        return index < 0 ? [launched] : [.. order.Skip(index).Distinct()];
    }

    /// <summary>Launches exactly <paramref name="backend"/>, without fallback.</summary>
    /// <remarks>CloakBrowser retries for up to <see cref="CloakBrowserSession.DefaultSeatRetryTimeout"/> while its only session seat is taken.</remarks>
    public static Task<IBrowserSession> LaunchAsync(BrowserBackend backend, bool headless = true, CancellationToken cancellationToken = default) =>
        LaunchAsync(backend, headless, rateLimiter: null, seatRetryTimeout: null, cancellationToken);

    // In an ordered launch a taken seat must fall through to the next backend at once; the order is retried as a whole instead.
    private static Task<IBrowserSession> LaunchInOrderAsync(BrowserBackend backend, bool headless, HostRateLimiter? rateLimiter, CancellationToken cancellationToken) =>
        LaunchAsync(backend, headless, rateLimiter, TimeSpan.Zero, cancellationToken);

    private static async Task<IBrowserSession> LaunchAsync(BrowserBackend backend, bool headless, HostRateLimiter? rateLimiter, TimeSpan? seatRetryTimeout, CancellationToken cancellationToken) =>
        backend switch
        {
            BrowserBackend.CloakBrowser => await CloakBrowserSession.LaunchAsync(headless, rateLimiter, cancellationToken, seatRetryTimeout).ConfigureAwait(false),
            BrowserBackend.Scrapling => await ScraplingBrowserSession.LaunchAsync(headless, rateLimiter: rateLimiter, cancellationToken: cancellationToken).ConfigureAwait(false),
            BrowserBackend.Camoufox => await CamoufoxBrowserSession.LaunchAsync(headless, rateLimiter, cancellationToken).ConfigureAwait(false),
            BrowserBackend.External => ExternalBrowserSession.FromEnvironment(),
            BrowserBackend.Lightpanda => await LightpandaBrowserSession.LaunchAsync(rateLimiter, cancellationToken: cancellationToken).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(backend), backend, null),
        };

    internal static IReadOnlyList<BrowserBackend> ParseOrder(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return DefaultOrder;
        }

        var order = new List<BrowserBackend>();
        foreach (var name in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var backend = name.ToUpperInvariant() switch
            {
                "CLOAKBROWSER" or "CLOAK" => BrowserBackend.CloakBrowser,
                "SCRAPLING" => BrowserBackend.Scrapling,
                "CAMOUFOX" => BrowserBackend.Camoufox,
                "EXTERNAL" => BrowserBackend.External,
                "LIGHTPANDA" => BrowserBackend.Lightpanda,
                _ => throw new InvalidOperationException(
                    $"Unknown {BackendVariable} backend '{name}'; use auto or a comma-separated list of cloakbrowser, scrapling, camoufox, lightpanda and external."),
            };
            if (!order.Contains(backend))
            {
                order.Add(backend);
            }
        }

        return order.Count > 0
            ? order
            : throw new InvalidOperationException(
                $"The {BackendVariable} value '{value}' names no backend; use auto or a comma-separated list of cloakbrowser, scrapling, camoufox, lightpanda and external.");
    }

    private static bool IsSeatTaken(Exception failure) => CloakBrowserSession.IsSeatTaken(failure.InnerException);

    private static string? SkipReason(BrowserBackend backend) => backend switch
    {
        BrowserBackend.CloakBrowser when string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(CloakBrowserLicenseVariable))
            => $"{CloakBrowserLicenseVariable} is not set",
        BrowserBackend.External when string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ExternalBrowserSession.EndpointVariable))
            => $"{ExternalBrowserSession.EndpointVariable} is not set",
        BrowserBackend.Lightpanda when string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(LightpandaBrowserSession.ExecutablePathVariable))
            && LightpandaBootstrap.UnsupportedReason(LightpandaBootstrap.CurrentTarget()) is { } unsupported
            => $"{unsupported}, or set {LightpandaBrowserSession.ExecutablePathVariable}",
        _ => null,
    };
}
