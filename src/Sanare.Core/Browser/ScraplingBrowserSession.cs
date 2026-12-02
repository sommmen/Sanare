using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Playwright;

namespace Sanare.Core.Browser;

/// <summary>
/// A running instance of Scrapling's Chromium (the Patchright build that <c>scrapling install</c> downloads) that
/// exposes a Chrome DevTools Protocol endpoint. It needs no license and any number can run side by side.
/// </summary>
/// <remarks>
/// <para>
/// agent-browser attaches through <see cref="AgentBrowserMcp"/> exactly as it does for CloakBrowser, and Python code can
/// share the same browser through Scrapling's <c>RemoteSession(cdp_url=...)</c> with <see cref="CdpEndpoint"/>.
/// </para>
/// <para>
/// The executable comes from <c>SCRAPLING_EXECUTABLE_PATH</c> when set, otherwise it is asked from the Python in
/// <c>SANARE_SCRAPLING_PYTHON</c> (default <c>python</c>) that has Scrapling installed
/// (<c>pip install "scrapling[fetchers]"</c> then <c>scrapling install</c>).
/// </para>
/// </remarks>
public sealed class ScraplingBrowserSession : IBrowserSession
{
    /// <summary>The environment variable Scrapling itself reads for a custom browser executable.</summary>
    public const string ExecutablePathVariable = "SCRAPLING_EXECUTABLE_PATH";

    /// <summary>The environment variable naming the Python interpreter that has Scrapling installed.</summary>
    public const string PythonVariable = "SANARE_SCRAPLING_PYTHON";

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
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private (IPlaywright Playwright, IBrowser Browser)? _connection;

    private ScraplingBrowserSession(Process process, string userDataDir, int cdpPort)
    {
        _process = process;
        _userDataDir = userDataDir;
        CdpPort = cdpPort;
    }

    /// <inheritdoc />
    public int CdpPort { get; }

    /// <inheritdoc />
    public Uri CdpEndpoint => DevTools.Endpoint(CdpPort);

    /// <summary>Launches Scrapling's Chromium with a DevTools endpoint on a free loopback port.</summary>
    /// <param name="headless">Whether to run without a window.</param>
    /// <param name="executablePath">The Chromium to launch; located as described on the type when omitted.</param>
    /// <param name="cancellationToken">Cancels the launch.</param>
    /// <exception cref="InvalidOperationException">Scrapling's Chromium could not be found or never opened its DevTools endpoint.</exception>
    public static async Task<ScraplingBrowserSession> LaunchAsync(
        bool headless = true,
        string? executablePath = null,
        CancellationToken cancellationToken = default)
    {
        executablePath ??= await TryFindChromiumAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Scrapling's Chromium was not found. Run 'pip install \"scrapling[fetchers]\"' and 'scrapling install', "
                + $"or set {ExecutablePathVariable}.");

        var userDataDir = Directory.CreateTempSubdirectory("sanare-scrapling-").FullName;
        var startInfo = new ProcessStartInfo(executablePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in BuildArguments(userDataDir, headless))
        {
            startInfo.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Could not start {executablePath}.");
        }
        catch
        {
            TryDeleteDirectory(userDataDir);
            throw;
        }

        // Chromium is chatty on stderr; drain both pipes so it never blocks on a full buffer.
        process.OutputDataReceived += static (_, _) => { };
        process.ErrorDataReceived += static (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            var port = await WaitForActivePortAsync(process, userDataDir, cancellationToken).ConfigureAwait(false);
            await DevTools.WaitForEndpointAsync(
                DevTools.Endpoint(port),
                static version => version.Contains("webSocketDebuggerUrl", StringComparison.Ordinal),
                "Scrapling's Chromium",
                TimeSpan.FromSeconds(10),
                cancellationToken).ConfigureAwait(false);
            return new ScraplingBrowserSession(process, userDataDir, port);
        }
        catch
        {
            await StopAsync(process, userDataDir).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Returns the path of Scrapling's Chromium, or <see langword="null"/> when neither <c>SCRAPLING_EXECUTABLE_PATH</c>
    /// nor a Python with Scrapling's browsers installed provides one.
    /// </summary>
    public static async Task<string?> TryFindChromiumAsync(CancellationToken cancellationToken = default)
    {
        if (Environment.GetEnvironmentVariable(ExecutablePathVariable) is { Length: > 0 } configured)
        {
            return File.Exists(configured) ? configured : null;
        }

        var python = Environment.GetEnvironmentVariable(PythonVariable) is { Length: > 0 } custom
            ? custom
            : OperatingSystem.IsWindows() ? "python" : "python3";
        var startInfo = new ProcessStartInfo(python)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "-c", ChromiumLocatorScript },
        };

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                KillQuietly(process);
                await ObserveAsync(output, error).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                return null;
            }

            var path = (await output.ConfigureAwait(false)).Trim();
            await ObserveAsync(error).ConfigureAwait(false);
            return process.ExitCode == 0 && File.Exists(path) ? path : null;
        }
        catch (Win32Exception)
        {
            return null;
        }
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
        }
    }

    private static async Task ObserveAsync(params Task[] reads)
    {
        foreach (var read in reads)
        {
            try
            {
                await read.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException)
            {
            }
        }
    }

    /// <inheritdoc />
    public async Task<IBrowserContext> NewContextAsync()
    {
        await _connectGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_connection is null)
            {
                var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
                try
                {
                    _connection = (playwright, await playwright.Chromium.ConnectOverCDPAsync(CdpEndpoint.ToString()).ConfigureAwait(false));
                }
                catch
                {
                    playwright.Dispose();
                    throw;
                }
            }

            return await _connection.Value.Browser.NewContextAsync().ConfigureAwait(false);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <summary>Closes the browser and deletes its temporary profile.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_connection is var (playwright, browser))
        {
            _connection = null;
            try
            {
                await browser.DisposeAsync().ConfigureAwait(false);
            }
            catch (PlaywrightException)
            {
            }

            playwright.Dispose();
        }

        await StopAsync(_process, _userDataDir).ConfigureAwait(false);
    }

    internal static IReadOnlyList<string> BuildArguments(string userDataDir, bool headless) =>
    [
        .. StealthArgs,
        .. headless ? new[] { "--headless" } : [],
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

    private static async Task<int> WaitForActivePortAsync(Process process, string userDataDir, CancellationToken cancellationToken)
    {
        var file = Path.Combine(userDataDir, "DevToolsActivePort");
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);

        while (DateTimeOffset.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                throw new InvalidOperationException($"Scrapling's Chromium exited with code {process.ExitCode} before opening DevTools.");
            }

            try
            {
                if (File.Exists(file))
                {
                    var contents = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
                    // Without a line break the port may be a partially written prefix such as 412 of 41235.
                    if (contents.Contains('\n', StringComparison.Ordinal) && ParseActivePort(contents) is { } port)
                    {
                        return port;
                    }
                }
            }
            catch (IOException)
            {
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException("Scrapling's Chromium did not report a DevTools port.");
    }

    private static async Task StopAsync(Process process, string userDataDir)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or TimeoutException)
        {
        }
        finally
        {
            process.Dispose();
        }

        // Child processes can hold profile files briefly after the browser exits.
        for (var attempt = 0; attempt < 10 && Directory.Exists(userDataDir); attempt++)
        {
            if (TryDeleteDirectory(userDataDir))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
        }
    }

    private static bool TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
