using System.Diagnostics;
using Sanare.Core.Throttling;

namespace Sanare.Core.Browser;

/// <summary>
/// A running instance of Scrapling's Chromium (the Patchright build that <c>scrapling install</c> downloads) that
/// exposes a Chrome DevTools Protocol endpoint. It needs no license and any number can run side by side.
/// </summary>
/// <remarks>
/// <para>
/// agent-browser attaches through <see cref="AgentBrowserMcp"/> exactly as it does for CloakBrowser, and Python code can
/// share the same browser through Scrapling's <c>RemoteSession(cdp_url=...)</c> with <see cref="Endpoint"/>.
/// </para>
/// <para>
/// The executable comes from <c>SCRAPLING_EXECUTABLE_PATH</c> when set. Otherwise <see cref="BrowserTooling"/> installs
/// the pinned Scrapling release and its Chromium into a Sanare-managed Python environment on first use, and reinstalls
/// them whenever Renovate bumps the pin, so the browser stays current without manual steps.
/// </para>
/// </remarks>
public sealed class ScraplingBrowserSession : IBrowserSession
{
    /// <summary>The environment variable Scrapling itself reads for a custom browser executable.</summary>
    public const string ExecutablePathVariable = "SCRAPLING_EXECUTABLE_PATH";

    private const string ChromiumLocatorScript =
        "from patchright.sync_api import sync_playwright\nwith sync_playwright() as p: print(p.chromium.executable_path)";

    // A subset of Scrapling's DEFAULT_ARGS and STEALTH_ARGS (scrapling/engines/constants.py) that apply at launch.
    private static readonly string[] StealthArgs =
    [
        "--no-pings",
        "--no-first-run",
        "--disable-infobars",
        "--disable-breakpad",
        "--no-service-autorun",
        "--homepage=about:blank",
        "--password-store=basic",
        "--disable-hang-monitor",
        "--no-default-browser-check",
        "--disable-session-crashed-bubble",
        "--disable-search-engine-choice-screen",
        "--test-type",
        "--mute-audio",
        "--disable-sync",
        "--hide-scrollbars",
        "--start-maximized",
        "--window-position=0,0",
        "--window-size=1920,1080",
        "--force-color-profile=srgb",
        "--font-render-hinting=none",
        "--disable-translate",
        "--disable-background-networking",
        "--disable-renderer-backgrounding",
        "--disable-ipc-flooding-protection",
        "--disable-background-timer-throttling",
        "--disable-backgrounding-occluded-windows",
        "--disable-client-side-phishing-detection",
        "--disable-blink-features=AutomationControlled",
        "--blink-settings=primaryHoverType=2,availableHoverTypes=2,primaryPointerType=4,availablePointerTypes=4",
        "--disable-features=AudioServiceOutOfProcess,TranslateUI,BlinkGenPropertyTrees",
    ];

    private readonly Process _process;
    private readonly string _userDataDir;
    private volatile bool _disposed;

    private ScraplingBrowserSession(Process process, string userDataDir, int cdpPort)
    {
        _process = process;
        _userDataDir = userDataDir;
        CdpPort = cdpPort;
    }

    /// <summary>Gets the throttle pacing every navigation in this browser, from Playwright and agent-browser alike.</summary>
    public BrowserThrottle? Throttle { get; private set; }

    /// <summary>Gets the loopback port the browser's DevTools endpoint listens on.</summary>
    public int CdpPort { get; }

    /// <inheritdoc />
    public BrowserProtocol Protocol => BrowserProtocol.Cdp;

    /// <inheritdoc />
    public Uri Endpoint => DevTools.Endpoint(CdpPort);

    internal bool IsAlive => !_disposed && BrowserProcess.IsRunning(_process);

    /// <summary>Launches Scrapling's Chromium with a DevTools endpoint on a free loopback port.</summary>
    /// <param name="headless">Whether to run without a window.</param>
    /// <param name="executablePath">The Chromium to launch; located as described on the type when omitted.</param>
    /// <param name="rateLimiter">
    /// The per-host limiter every navigation goes through; a new one with <see cref="RateLimitOptions.Default"/> when
    /// omitted. Share one instance between sessions that visit the same sites.
    /// </param>
    /// <param name="cancellationToken">Cancels the launch.</param>
    /// <exception cref="InvalidOperationException">Scrapling's Chromium could not be found or never opened its DevTools endpoint.</exception>
    public static async Task<ScraplingBrowserSession> LaunchAsync(
        bool headless = true,
        string? executablePath = null,
        HostRateLimiter? rateLimiter = null,
        CancellationToken cancellationToken = default)
    {
        executablePath ??= await FindChromiumAsync(cancellationToken).ConfigureAwait(false);

        var userDataDir = Directory.CreateTempSubdirectory("sanare-scrapling-").FullName;
        var process = BrowserProcess.Start(executablePath, BuildArguments(userDataDir, headless), userDataDir);
        try
        {
            var port = await BrowserProcess.WaitForAsync(
                process,
                ct => ReadActivePortAsync(userDataDir, ct),
                "Scrapling's Chromium reported its DevTools port",
                TimeSpan.FromSeconds(30),
                cancellationToken).ConfigureAwait(false);
            await DevTools.WaitForEndpointAsync(
                DevTools.Endpoint(port),
                static version => version.Contains("webSocketDebuggerUrl", StringComparison.Ordinal),
                "Scrapling's Chromium",
                TimeSpan.FromSeconds(10),
                cancellationToken).ConfigureAwait(false);
            var session = new ScraplingBrowserSession(process, userDataDir, port);
            session.Throttle = await BrowserThrottle.AttachAsync(session, rateLimiter ?? new HostRateLimiter(), cancellationToken)
                .ConfigureAwait(false);
            return session;
        }
        catch
        {
            await BrowserProcess.StopAsync(process, userDataDir).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Returns the path of Scrapling's Chromium: <c>SCRAPLING_EXECUTABLE_PATH</c> when set, otherwise the pinned build that
    /// <see cref="BrowserTooling"/> installs or updates first.
    /// </summary>
    /// <exception cref="InvalidOperationException">The configured executable is missing, or Scrapling could not be installed.</exception>
    public static async Task<string> FindChromiumAsync(CancellationToken cancellationToken = default)
    {
        if (Environment.GetEnvironmentVariable(ExecutablePathVariable) is { Length: > 0 } configured)
        {
            return File.Exists(configured)
                ? configured
                : throw new InvalidOperationException($"{ExecutablePathVariable} points at {configured}, which does not exist.");
        }

        var python = await BrowserTooling.EnsureScraplingAsync(cancellationToken).ConfigureAwait(false);
        var result = await BrowserTooling.RunAsync(
            python,
            ["-c", ChromiumLocatorScript],
            TimeSpan.FromMinutes(1),
            cancellationToken,
            BrowserTooling.ScraplingEnvironment(python)).ConfigureAwait(false);
        var path = result is { ExitCode: 0 } ? result.Output.Trim() : null;
        return File.Exists(path)
            ? path
            : throw new InvalidOperationException($"Scrapling is installed but its Chromium was not found: {result?.Error.Trim()}");
    }

    /// <summary>Closes the browser and deletes its temporary profile.</summary>
    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        if (Throttle is not null)
        {
            await Throttle.DisposeAsync().ConfigureAwait(false);
        }

        await BrowserProcess.StopAsync(_process, _userDataDir).ConfigureAwait(false);
    }

    internal static IReadOnlyList<string> BuildArguments(string userDataDir, bool headless) => BuildArguments(userDataDir, headless, ChromiumSandbox.ShouldDisable());

    internal static IReadOnlyList<string> BuildArguments(string userDataDir, bool headless, bool disableSandbox) =>
    [
        .. StealthArgs,
        .. headless ? new[] { "--headless" } : [],
        // Only where the sandbox cannot work (root, containers, blocked user namespaces); see ChromiumSandbox.
        .. disableSandbox ? new[] { "--no-sandbox" } : [],
        // Port 0 lets Chromium pick a free port itself and report it in DevToolsActivePort, avoiding a bind race.
        "--remote-debugging-port=0",
        "--remote-debugging-address=127.0.0.1",
        $"--user-data-dir={userDataDir}",
        "about:blank",
    ];

    internal static int? ParseActivePort(string contents)
    {
        var firstLine = contents.AsSpan().Trim();
        var newline = firstLine.IndexOfAny('\r', '\n');
        if (newline >= 0)
        {
            firstLine = firstLine[..newline];
        }

        return int.TryParse(firstLine, out var port) && port is > 0 and <= 65535 ? port : null;
    }

    private static async Task<int?> ReadActivePortAsync(string userDataDir, CancellationToken cancellationToken)
    {
        var file = Path.Combine(userDataDir, "DevToolsActivePort");
        if (!File.Exists(file))
        {
            return null;
        }

        var contents = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
        // Without a line break the port may be a partially written prefix such as 412 of 41235.
        return contents.Contains('\n', StringComparison.Ordinal) ? ParseActivePort(contents) : null;
    }
}
