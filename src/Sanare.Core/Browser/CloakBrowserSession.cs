using System.Diagnostics;
using CloakBrowser;
using Sanare.Core.Throttling;

namespace Sanare.Core.Browser;

/// <summary>
/// A running CloakBrowser (stealth Chromium) instance that exposes a Chrome DevTools Protocol endpoint, so
/// out-of-process tools such as agent-browser can drive it.
/// </summary>
/// <remarks>
/// CloakBrowser reads its license key from <c>CLOAKBROWSER_LICENSE_KEY</c> and downloads its Chromium build on first
/// launch. The free tier allows one session at a time, so dispose the session promptly to free it; a launch that finds
/// the seat taken retries briefly, and <see cref="BrowserLauncher"/> falls back to other browsers when it stays unavailable.
/// </remarks>
public sealed class CloakBrowserSession : IBrowserSession
{
    /// <summary>
    /// CloakBrowser's environment variable pinning the exact build it downloads and launches, such as <c>158.0.8127.36.1</c>.
    /// When it is set, a launch that runs any other build fails instead of silently running the latest one.
    /// </summary>
    public const string VersionVariable = "CLOAKBROWSER_VERSION";

    private static readonly TimeSpan SeatRetryInterval = TimeSpan.FromSeconds(5);

    private readonly CloakBrowserHandle _browser;
    private volatile bool _disposed;

    private CloakBrowserSession(CloakBrowserHandle browser, int cdpPort)
    {
        _browser = browser;
        CdpPort = cdpPort;
    }

    /// <summary>Gets how long <see cref="LaunchAsync"/> keeps retrying by default while CloakBrowser's only session seat is taken.</summary>
    public static TimeSpan DefaultSeatRetryTimeout { get; } = TimeSpan.FromSeconds(45);

    /// <summary>Gets the Chromium build this session runs, as CloakBrowser reports it.</summary>
    public string BrowserVersion => _browser.Browser.Version;

    /// <summary>Gets the throttle pacing every navigation in this browser, from Playwright and agent-browser alike.</summary>
    public BrowserThrottle? Throttle { get; private set; }

    /// <summary>Gets the loopback port the browser's DevTools endpoint listens on.</summary>
    public int CdpPort { get; }

    /// <inheritdoc />
    public BrowserProtocol Protocol => BrowserProtocol.Cdp;

    /// <inheritdoc />
    public Uri Endpoint => DevTools.Endpoint(CdpPort);

    internal bool IsAlive => !_disposed && _browser.Browser.IsConnected;

    /// <summary>Launches CloakBrowser with a DevTools endpoint on a free loopback port.</summary>
    /// <param name="headless">Whether to run without a window.</param>
    /// <param name="rateLimiter">
    /// The per-host limiter every navigation goes through; a new one with <see cref="RateLimitOptions.Default"/> when
    /// omitted. Share one instance between sessions that visit the same sites.
    /// </param>
    /// <param name="cancellationToken">Cancels waiting for the seat, the DevTools endpoint and attaching the throttle.</param>
    /// <param name="seatRetryTimeout">
    /// How long to keep retrying while the free key's only session seat is taken, which a browser that has just closed or
    /// crashed still holds for a while; <see cref="DefaultSeatRetryTimeout"/> when omitted, <see cref="TimeSpan.Zero"/> to fail at once.
    /// </param>
    /// <exception cref="CloakBrowserLicenseError">The seat stayed taken for <paramref name="seatRetryTimeout"/>, or the license was refused.</exception>
    /// <exception cref="InvalidOperationException">
    /// The browser started but its DevTools endpoint never answered, or it is not the build <see cref="VersionVariable"/> pins.
    /// </exception>
    public static async Task<CloakBrowserSession> LaunchAsync(
        bool headless = true,
        HostRateLimiter? rateLimiter = null,
        CancellationToken cancellationToken = default,
        TimeSpan? seatRetryTimeout = null)
    {
        var port = DevTools.FreeLoopbackPort();
        var browser = await RetryWhileSeatTakenAsync(
            () => CloakLauncher.LaunchAsync(new LaunchOptions
            {
                Headless = headless,
                Args = [$"--remote-debugging-port={port}"],
            }),
            seatRetryTimeout ?? DefaultSeatRetryTimeout,
            SeatRetryInterval,
            cancellationToken).ConfigureAwait(false);

        var session = new CloakBrowserSession(browser, port);
        try
        {
            var expected = browser.Browser.Version;
            EnsurePinnedBuild(Environment.GetEnvironmentVariable(VersionVariable), expected);

            // The port is released before Chromium binds it, so confirm the endpoint really is this browser's.
            await DevTools.WaitForEndpointAsync(
                session.Endpoint,
                version => version.Contains(expected, StringComparison.Ordinal),
                "CloakBrowser",
                TimeSpan.FromSeconds(10),
                cancellationToken).ConfigureAwait(false);
            session.Throttle = await BrowserThrottle.AttachAsync(browser.RawBrowser, rateLimiter ?? new HostRateLimiter(), cancellationToken).ConfigureAwait(false);
            Trace.TraceInformation($"Sanare launched CloakBrowser Chromium {expected}.");
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Throws when <paramref name="pin"/> names a CloakBrowser build (such as <c>158.0.8127.36.1</c>) other than the
    /// Chromium <paramref name="launched"/> reports (such as <c>158.0.8127.36</c>); CloakBrowser silently ignores a pin
    /// it cannot honour, as with a free key.
    /// </summary>
    internal static void EnsurePinnedBuild(string? pin, string launched)
    {
        if (pin?.Trim() is not { Length: > 0 } build)
        {
            return;
        }

        var chromium = string.Join('.', build.Split('.').Take(4));
        if (!string.Equals(chromium, launched.Trim(), StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"{VersionVariable} pins CloakBrowser build {build}, but it launched Chromium {launched}. A pin needs a CloakBrowser Pro key; a free key always runs the latest build.");
        }
    }

    internal static bool IsSeatTaken(Exception? failure) =>
        failure is CloakBrowserLicenseError license
        && license.Message.Contains("session limit", StringComparison.OrdinalIgnoreCase);

    internal static async Task<T> RetryWhileSeatTakenAsync<T>(
        Func<Task<T>> launch,
        TimeSpan timeout,
        TimeSpan interval,
        CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return await launch().ConfigureAwait(false);
            }
            catch (CloakBrowserLicenseError exception) when (IsSeatTaken(exception) && elapsed.Elapsed < timeout)
            {
                var remaining = timeout - elapsed.Elapsed;
                var delay = remaining < interval ? remaining : interval;
                // Task.Delay truncates to whole milliseconds, so a sub-millisecond remainder would spin the loop.
                var wholeMilliseconds = Math.Max(1, Math.Ceiling(delay.TotalMilliseconds));
                await Task.Delay(TimeSpan.FromMilliseconds(wholeMilliseconds), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Closes the browser, releasing the CloakBrowser session.</summary>
    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        if (Throttle is not null)
        {
            await Throttle.DisposeAsync().ConfigureAwait(false);
        }

        await _browser.DisposeAsync().ConfigureAwait(false);
    }
}
