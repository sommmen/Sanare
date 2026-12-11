using System.Diagnostics;
using Sanare.Core.Throttling;

namespace Sanare.Core.Browser;

/// <summary>
/// A running <c>lightpanda serve</c> process: a fast, headless browser without a rendering engine that exposes a Chrome
/// DevTools Protocol endpoint on a free loopback port. It is cheap to start and not stealthy, so it suits pages that do not
/// need rendering or bot evasion; <see cref="BrowserLauncher"/> only uses it when it is named in the backend order.
/// </summary>
/// <remarks>
/// <para>
/// The binary comes from <c>SANARE_LIGHTPANDA_PATH</c> when set, otherwise <see cref="BrowserTooling"/> downloads the release
/// pinned in <c>Tooling/lightpanda/lightpanda.json</c> (checked against its SHA-256) into the tools directory. Lightpanda
/// publishes builds for Linux and macOS on x64 and arm64 only, so on Windows the backend is unavailable unless
/// <c>SANARE_LIGHTPANDA_PATH</c> names a wrapper, such as a script that runs the Linux binary in WSL.
/// </para>
/// <para>
/// Every session owns its process, so nothing is shared between runs and <see cref="BrowserPool"/> does not pool it. Page navigations
/// are paced per host through <see cref="RateLimiter"/> (see there for how).
/// </para>
/// <para>
/// <see cref="Endpoint"/> is not Lightpanda's own: it is a Sanare-owned CDP proxy in front of it (<see cref="LightpandaProxy"/>) that
/// paces what agent-browser and other external clients navigate. Lightpanda's own endpoint stays available as <see cref="DirectEndpoint"/>.
/// </para>
/// </remarks>
public sealed class LightpandaBrowserSession : IBrowserSession
{
    /// <summary>The environment variable naming a Lightpanda executable (or a wrapper that starts one) to use instead of the pinned download.</summary>
    public const string ExecutablePathVariable = "SANARE_LIGHTPANDA_PATH";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(2) };

    private readonly Process _process;
    private readonly LightpandaProxy _proxy;
    private readonly string _profileDir;
    private volatile bool _disposed;

    private LightpandaBrowserSession(Process process, LightpandaProxy proxy, string profileDir, int directPort, HostRateLimiter rateLimiter)
    {
        _process = process;
        _proxy = proxy;
        _profileDir = profileDir;
        DirectEndpoint = DevTools.Endpoint(directPort);
        RateLimiter = rateLimiter;
    }

    /// <summary>
    /// Gets the limiter pacing this browser's page navigations per host. Lightpanda keeps each page on the connection that opened
    /// it, so <see cref="BrowserThrottle"/> cannot intercept them from outside. Navigations made through <see cref="Endpoint"/>, such as
    /// agent-browser's, are paced by the proxy there; <see cref="Scripting.PlaywrightScriptRunner"/> attaches to <see cref="DirectEndpoint"/>
    /// and has its script host pace them through this limiter instead.
    /// </summary>
    public HostRateLimiter RateLimiter { get; }

    /// <summary>Gets the loopback port of <see cref="Endpoint"/>, the paced proxy clients attach to.</summary>
    public int CdpPort => Endpoint.Port;

    /// <summary>
    /// Gets Lightpanda's own DevTools endpoint, which paces nothing. A client that paces its navigations itself, as the script host does,
    /// attaches here; everything else attaches to <see cref="Endpoint"/>.
    /// </summary>
    public Uri DirectEndpoint { get; }

    /// <inheritdoc />
    public BrowserProtocol Protocol => BrowserProtocol.Cdp;

    /// <inheritdoc />
    public Uri Endpoint => _proxy.Endpoint;

    internal bool IsAlive => !_disposed && BrowserProcess.IsRunning(_process);

    /// <summary>Launches <c>lightpanda serve</c> on a free loopback port.</summary>
    /// <param name="rateLimiter">
    /// The per-host limiter every navigation goes through; a new one with <see cref="RateLimitOptions.Default"/> when
    /// omitted. Share one instance between sessions that visit the same sites.
    /// </param>
    /// <param name="executablePath">The Lightpanda to launch; located as described on the type when omitted.</param>
    /// <param name="cancellationToken">Cancels the launch.</param>
    /// <exception cref="InvalidOperationException">Lightpanda is unavailable on this platform, could not be installed, or never opened its DevTools endpoint.</exception>
    public static async Task<LightpandaBrowserSession> LaunchAsync(
        HostRateLimiter? rateLimiter = null,
        string? executablePath = null,
        CancellationToken cancellationToken = default)
    {
        executablePath ??= await FindExecutableAsync(cancellationToken).ConfigureAwait(false);
        return await LaunchAsync(executablePath, DevTools.FreeLoopbackPort(), rateLimiter ?? new HostRateLimiter(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the path of Lightpanda: <c>SANARE_LIGHTPANDA_PATH</c> when set, otherwise the pinned release that
    /// <see cref="BrowserTooling"/> downloads on first use.
    /// </summary>
    /// <exception cref="InvalidOperationException">The configured executable is missing, Lightpanda has no build for this platform, or the download failed.</exception>
    public static async Task<string> FindExecutableAsync(CancellationToken cancellationToken = default)
    {
        if (Environment.GetEnvironmentVariable(ExecutablePathVariable) is { Length: > 0 } configured)
        {
            return File.Exists(configured)
                ? Path.GetFullPath(configured)
                : throw new InvalidOperationException($"{ExecutablePathVariable} points at {configured}, which does not exist.");
        }

        return await BrowserTooling.EnsureLightpandaAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stops the process.</summary>
    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        try
        {
            await _proxy.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            await BrowserProcess.StopAsync(_process, _profileDir).ConfigureAwait(false);
        }
    }

    internal static IReadOnlyList<string> BuildArguments(int port) =>
        ["serve", "--host", "127.0.0.1", "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture)];

    internal static IReadOnlyDictionary<string, string> ProcessEnvironment() => new Dictionary<string, string>
    {
        ["LIGHTPANDA_DISABLE_TELEMETRY"] = "true",
    };

    internal static async Task<LightpandaBrowserSession> LaunchAsync(
        string executablePath,
        int port,
        HostRateLimiter rateLimiter,
        CancellationToken cancellationToken)
    {
        // Lightpanda keeps no profile on disk; the path only satisfies BrowserProcess, which deletes it when it exists.
        var profileDir = Path.Combine(Path.GetTempPath(), $"sanare-lightpanda-{Guid.NewGuid():N}");
        var process = BrowserProcess.Start(executablePath, BuildArguments(port), profileDir, ProcessEnvironment());
        try
        {
            await BrowserProcess.WaitForAsync(
                process,
                ct => AnswersAsync(port, ct),
                "Lightpanda's DevTools endpoint answered",
                TimeSpan.FromSeconds(15),
                cancellationToken).ConfigureAwait(false);
            var proxy = LightpandaProxy.Start(DevTools.Endpoint(port), rateLimiter);
            return new LightpandaBrowserSession(process, proxy, profileDir, port, rateLimiter);
        }
        catch
        {
            await BrowserProcess.StopAsync(process, profileDir).ConfigureAwait(false);
            throw;
        }
    }

    // The port is released before Lightpanda binds it, so an answer must name Lightpanda to be this process's endpoint.
    private static async Task<bool?> AnswersAsync(int port, CancellationToken cancellationToken)
    {
        try
        {
            var version = await Http.GetStringAsync(new Uri(DevTools.Endpoint(port), "json/version"), cancellationToken).ConfigureAwait(false);
            return version.Contains("Lightpanda", StringComparison.Ordinal) ? true : null;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
