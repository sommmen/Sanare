using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sanare.Core.Throttling;

namespace Sanare.Core.Browser;

/// <summary>
/// A running <see href="https://camoufox.com">Camoufox</see> (stealth Firefox) that agent-browser drives over
/// WebDriver BiDi. Like Scrapling it needs no license and any number can run side by side, and it is a Gecko engine,
/// so Sanare does not depend on Chromium alone.
/// </summary>
/// <remarks>
/// <para>
/// The executable, the generated fingerprint (passed as <c>CAMOU_CONFIG_*</c> environment variables) and the Firefox
/// preferences all come from the pinned <c>camoufox</c> Python package, which <see cref="BrowserTooling"/> installs with
/// its browser into a Sanare-managed environment on first use and reinstalls whenever Renovate bumps the pin. Each
/// launch gets a fresh fingerprint.
/// </para>
/// <para>
/// Playwright cannot attach to Camoufox, so attach with agent-browser; extraction scripts instead launch a second Camoufox through Playwright's Firefox launcher (see <see cref="Sanare.Core.Scripting.PlaywrightScriptRunner"/>).
/// </para>
/// <para>
/// Firefox has no CDP <c>Fetch</c> interception and allows a single WebDriver BiDi session, which agent-browser needs. So
/// the launch installs a small WebExtension, with a one-off BiDi session it ends again, that asks a loopback
/// <see cref="NavigationGateServer"/> before every document request. The gate applies the same <see cref="HostRateLimiter"/>
/// rules as <see cref="BrowserThrottle"/>, so navigations from any client are paced and a 429, 403 or 5xx backs the host off.
/// </para>
/// </remarks>
public sealed class CamoufoxBrowserSession : IBrowserSession
{
    // Importing camoufox and loading its fingerprint network takes 15-80 s on a busy machine, while a warm interpreter
    // answers in well under a second with a fresh fingerprint, so one interpreter serves every launch in the process.
    private const string LaunchOptionsScript = """
        import json, os, sys, warnings
        warnings.simplefilter("ignore")
        out, sys.stdout = sys.stdout, sys.stderr
        from camoufox.utils import launch_options
        launch_options(headless=True, i_know_what_im_doing=True, addons=[])
        out.write("ready\n"); out.flush()
        for line in sys.stdin:
            try:
                r = json.loads(line)
                o = launch_options(headless=r["headless"], i_know_what_im_doing=True, addons=r["addons"])
                env = {k: str(v) for k, v in (o.get("env") or {}).items() if os.environ.get(k) != str(v)}
                reply = {"executable_path": str(o["executable_path"]), "env": env, "prefs": o.get("firefox_user_prefs") or {}}
            except Exception as e:
                reply = {"error": f"{type(e).__name__}: {e}"}
            out.write(json.dumps(reply) + "\n"); out.flush()
        """;

    private static readonly TimeSpan LaunchOptionsStartTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan LaunchOptionsRequestTimeout = TimeSpan.FromSeconds(90);
    private static readonly Lock LaunchOptionsWorkerLock = new();
    private static LaunchOptionsWorker? _launchOptionsWorker;

    private static readonly Dictionary<string, object> RemotePrefs = new()
    {
        ["devtools.debugger.remote-enabled"] = true,
        ["devtools.chrome.enabled"] = true,
        ["devtools.debugger.prompt-connection"] = false,
    };

    private readonly Process _process;
    private readonly string _profileDir;
    private readonly NavigationGateServer _gate;
    private readonly bool _headless;
    private readonly SemaphoreSlim _scriptLaunchLock = new(1, 1);
    private LaunchOptions? _scriptLaunch;
    private volatile bool _disposed;

    private CamoufoxBrowserSession(Process process, string profileDir, int bidiPort, int devToolsPort, NavigationGateServer gate, HostRateLimiter rateLimiter, bool headless)
    {
        _process = process;
        _profileDir = profileDir;
        _gate = gate;
        _headless = headless;
        BiDiPort = bidiPort;
        DevToolsPort = devToolsPort;
        RateLimiter = rateLimiter;
    }

    /// <summary>Gets the limiter every navigation in this browser goes through, from agent-browser and any other client.</summary>
    public HostRateLimiter RateLimiter { get; }

    /// <summary>Gets the loopback port of the WebDriver BiDi socket.</summary>
    public int BiDiPort { get; }

    /// <summary>Gets the loopback port of the Firefox DevTools (RDP) server.</summary>
    public int DevToolsPort { get; }

    /// <inheritdoc />
    public BrowserProtocol Protocol => BrowserProtocol.WebDriverBiDi;

    /// <inheritdoc />
    public Uri Endpoint => BuildEndpoint(BiDiPort, DevToolsPort);

    /// <summary>Launches Camoufox with WebDriver BiDi and DevTools servers on free loopback ports.</summary>
    /// <param name="headless">Whether to run without a window.</param>
    /// <param name="rateLimiter">
    /// The per-host limiter every navigation goes through; a new one with <see cref="RateLimitOptions.Default"/> when
    /// omitted. Share one instance between sessions that visit the same sites.
    /// </param>
    /// <param name="cancellationToken">Cancels the launch.</param>
    /// <exception cref="InvalidOperationException">Camoufox is not installed or never opened its remote endpoints.</exception>
    public static async Task<CamoufoxBrowserSession> LaunchAsync(
        bool headless = true,
        HostRateLimiter? rateLimiter = null,
        CancellationToken cancellationToken = default)
    {
        var options = await GetLaunchOptionsAsync(headless, null, cancellationToken).ConfigureAwait(false);
        rateLimiter ??= new HostRateLimiter();

        var profileDir = Directory.CreateTempSubdirectory("sanare-camoufox-").FullName;
        int devToolsPort;
        System.Diagnostics.Process process;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(profileDir, "user.js"), BuildUserJs(options.Prefs), cancellationToken).ConfigureAwait(false);

            // Firefox has no port-0 discovery for the DevTools server, unlike BiDi, so its port is picked up front.
            devToolsPort = DevTools.FreeLoopbackPort();
            process = BrowserProcess.Start(options.ExecutablePath, BuildArguments(profileDir, devToolsPort, headless), profileDir, options.Env);
        }
        catch
        {
            TryDeleteProfile(profileDir);
            throw;
        }

        NavigationGateServer? gate = null;
        try
        {
            gate = NavigationGateServer.Start(rateLimiter);
            var bidiPort = await BrowserProcess.WaitForAsync(
                process,
                ct => ReadBiDiPortAsync(profileDir, ct),
                "Camoufox reported its WebDriver BiDi port",
                TimeSpan.FromSeconds(30),
                cancellationToken).ConfigureAwait(false);
            await BrowserProcess.WaitForAsync(
                process,
                ct => IsListeningAsync(devToolsPort, ct),
                "Camoufox opened its DevTools server",
                TimeSpan.FromSeconds(10),
                cancellationToken).ConfigureAwait(false);
            await InstallThrottleAsync(bidiPort, profileDir, gate.BaseUri, cancellationToken).ConfigureAwait(false);
            return new CamoufoxBrowserSession(process, profileDir, bidiPort, devToolsPort, gate, rateLimiter, headless);
        }
        catch
        {
            await BrowserProcess.StopAsync(process, profileDir).ConfigureAwait(false);
            if (gate is not null)
            {
                await gate.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    // Firefox allows one BiDi session; the extension outlives it, so the session is ended for agent-browser to take.
    private static async Task InstallThrottleAsync(int bidiPort, string profileDir, Uri gate, CancellationToken cancellationToken)
    {
        var extensionDir = ThrottleExtensionDirectory(profileDir);
        FirefoxThrottleExtension.Write(extensionDir, gate);

        await using var connection = await BiDiConnection.OpenSessionAsync(new Uri($"ws://127.0.0.1:{bidiPort}/session"), cancellationToken).ConfigureAwait(false);
        await connection.SendAsync(
            "webExtension.install",
            new JsonObject { ["extensionData"] = new JsonObject { ["type"] = "path", ["path"] = extensionDir } },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Gets the address of the rate-limit gate a script's own Firefox handshakes with.</summary>
    internal Uri GateUri => _gate.BaseUri;

    internal bool IsAlive => !_disposed && BrowserProcess.IsRunning(_process);

    private static string ThrottleExtensionDirectory(string profileDir) => Path.Combine(profileDir, "sanare-throttle");

    /// <summary>
    /// Gets what a script host needs to start its own throttled Firefox from this session's Camoufox build and
    /// fingerprint. Playwright cannot attach to Camoufox, so scripts get a second browser; it loads the same throttle
    /// extension, so its navigations share this session's <see cref="RateLimiter"/> with agent-browser's.
    /// </summary>
    internal async Task<LaunchOptions> GetScriptLaunchOptionsAsync(CancellationToken cancellationToken)
    {
        await _scriptLaunchLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return _scriptLaunch ??= await GetLaunchOptionsAsync(_headless, ThrottleExtensionDirectory(_profileDir), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _scriptLaunchLock.Release();
        }
    }

    private static void TryDeleteProfile(string profileDir)
    {
        try
        {
            Directory.Delete(profileDir, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Closes the browser and deletes its temporary profile.</summary>
    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await BrowserProcess.StopAsync(_process, _profileDir).ConfigureAwait(false);
        await _gate.DisposeAsync().ConfigureAwait(false);
        _scriptLaunchLock.Dispose();
    }

    internal static Uri BuildEndpoint(int bidiPort, int devToolsPort) => new($"ws://127.0.0.1:{bidiPort}/session?devtools={devToolsPort}");

    internal static IReadOnlyList<string> BuildArguments(string profileDir, int devToolsPort, bool headless) =>
    [
        .. headless ? new[] { "--headless" } : [],
        // Port 0 lets Firefox pick the BiDi port itself and report it in WebDriverBiDiServer.json.
        "--remote-debugging-port=0",
        "--start-debugger-server",
        devToolsPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "--profile",
        profileDir,
        "--no-remote",
        "about:blank",
    ];

    internal static string BuildUserJs(IReadOnlyDictionary<string, JsonElement> prefs)
    {
        var builder = new StringBuilder();
        foreach (var (name, value) in prefs)
        {
            if (!RemotePrefs.ContainsKey(name))
            {
                AppendPref(builder, name, value.GetRawText());
            }
        }

        foreach (var (name, value) in RemotePrefs)
        {
            AppendPref(builder, name, JsonSerializer.Serialize(value));
        }

        return builder.ToString();
    }

    internal static int? ParseBiDiPort(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("ws_port", out var port) && port.TryGetInt32(out var value) && value is > 0 and <= 65535
                ? value
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void AppendPref(StringBuilder builder, string name, string jsonValue) =>
        builder.Append("user_pref(").Append(JsonSerializer.Serialize(name)).Append(", ").Append(jsonValue).Append(");\n");

    private static async Task<LaunchOptions> GetLaunchOptionsAsync(bool headless, string? addonDirectory, CancellationToken cancellationToken)
    {
        var python = await BrowserTooling.EnsureCamoufoxAsync(cancellationToken).ConfigureAwait(false);
        var request = JsonSerializer.Serialize(new { headless, addons = addonDirectory is null ? Array.Empty<string>() : [addonDirectory] });
        string response;
        try
        {
            response = await LaunchOptionsWorkerFor(python).RequestAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidOperationException($"Camoufox is installed but could not generate launch options: {exception.Message}", exception);
        }

        LaunchOptionsJson? options;
        try
        {
            options = JsonSerializer.Deserialize<LaunchOptionsJson>(response);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"Camoufox returned unreadable launch options: {response}", exception);
        }

        return options switch
        {
            { Error: { Length: > 0 } error } => throw new InvalidOperationException($"Camoufox is installed but could not generate launch options: {error}"),
            { ExecutablePath: { Length: > 0 } path } when File.Exists(path) => new LaunchOptions(path, options.Env ?? [], options.Prefs ?? [], headless),
            _ => throw new InvalidOperationException($"Camoufox reported a browser that does not exist: {options?.ExecutablePath}"),
        };
    }

    private static LaunchOptionsWorker LaunchOptionsWorkerFor(string python)
    {
        lock (LaunchOptionsWorkerLock)
        {
            if (_launchOptionsWorker is { } current && current.FileName == python)
            {
                return current;
            }

            // A tooling update moved the environment; the old interpreter is stopped once its in-flight request is answered.
            _ = _launchOptionsWorker?.DisposeAsync().AsTask();
            return _launchOptionsWorker = new LaunchOptionsWorker(python, ["-c", LaunchOptionsScript], LaunchOptionsStartTimeout, LaunchOptionsRequestTimeout);
        }
    }

    private static async Task<int?> ReadBiDiPortAsync(string profileDir, CancellationToken cancellationToken)
    {
        var file = Path.Combine(profileDir, "WebDriverBiDiServer.json");
        return File.Exists(file) ? ParseBiDiPort(await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false)) : null;
    }

    private static async Task<bool?> IsListeningAsync(int port, CancellationToken cancellationToken)
    {
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(System.Net.IPAddress.Loopback, port, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    internal sealed record LaunchOptions(string ExecutablePath, IReadOnlyDictionary<string, string> Env, IReadOnlyDictionary<string, JsonElement> Prefs, bool Headless);

    private sealed class LaunchOptionsJson
    {
        [System.Text.Json.Serialization.JsonPropertyName("executable_path")]
        public string? ExecutablePath { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("env")]
        public Dictionary<string, string>? Env { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("prefs")]
        public Dictionary<string, JsonElement>? Prefs { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("error")]
        public string? Error { get; init; }
    }

    /// <summary>
    /// A long-lived interpreter that answers one JSON line per request line. It is started on first use, answers one
    /// request at a time, and is restarted after it exits, times out or a request is cancelled.
    /// </summary>
    internal sealed class LaunchOptionsWorker : IAsyncDisposable
    {
        private const int ErrorLinesKept = 20;
        private readonly IReadOnlyList<string> _arguments;
        private readonly TimeSpan _startTimeout;
        private readonly TimeSpan _requestTimeout;
        private readonly SemaphoreSlim _lock = new(1, 1);
        private readonly Queue<string> _errorLines = new();
        private Process? _process;
        private bool _disposed;

        public LaunchOptionsWorker(string fileName, IReadOnlyList<string> arguments, TimeSpan startTimeout, TimeSpan requestTimeout)
        {
            FileName = fileName;
            _arguments = arguments;
            _startTimeout = startTimeout;
            _requestTimeout = requestTimeout;
        }

        public string FileName { get; }

        /// <summary>Sends one request line and returns the reply line.</summary>
        /// <exception cref="InvalidOperationException">The interpreter could not start, exited or did not answer in time.</exception>
        public async Task<string> RequestAsync(string request, CancellationToken cancellationToken)
        {
            await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_process is not { HasExited: false })
                {
                    Stop();
                    _process = Start();
                    await ReadLineAsync(_process, _startTimeout, "loading the camoufox package and its fingerprint model", cancellationToken).ConfigureAwait(false);
                }

                try
                {
                    await _process.StandardInput.WriteLineAsync(request.AsMemory(), cancellationToken).ConfigureAwait(false);
                    await _process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (IOException exception)
                {
                    throw await FailureAsync(_process, "receiving the request", exception).ConfigureAwait(false);
                }

                return await ReadLineAsync(_process, _requestTimeout, "generating launch options", cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                Stop();
                throw;
            }
            finally
            {
                // A caller that picked this worker just before it was replaced is still answered, without leaving it running.
                if (_disposed)
                {
                    Stop();
                }

                _lock.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _lock.WaitAsync().ConfigureAwait(false);
            try
            {
                _disposed = true;
                Stop();
            }
            finally
            {
                _lock.Release();
            }
        }

        private Process Start()
        {
            var startInfo = new ProcessStartInfo(FileName)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var argument in _arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            startInfo.Environment.Remove(BrowserTooling.GitHubTokenVariable);
            startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
            lock (_errorLines)
            {
                _errorLines.Clear();
            }

            Process process;
            try
            {
                process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Could not start {FileName}.");
            }
            catch (System.ComponentModel.Win32Exception exception)
            {
                throw new InvalidOperationException($"Could not start {FileName}: {exception.Message}", exception);
            }

            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is { } line)
                {
                    lock (_errorLines)
                    {
                        _errorLines.Enqueue(line);
                        while (_errorLines.Count > ErrorLinesKept)
                        {
                            _errorLines.Dequeue();
                        }
                    }
                }
            };
            process.BeginErrorReadLine();
            return process;
        }

        private async Task<string> ReadLineAsync(Process process, TimeSpan timeout, string stage, CancellationToken cancellationToken)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            string? line;
            try
            {
                line = await process.StandardOutput.ReadLineAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException(
                    $"Timed out after {timeout} while {stage} in {FileName} (process {process.Id}, still running).{ErrorTail()}");
            }

            return line ?? throw await FailureAsync(process, stage, null).ConfigureAwait(false);
        }

        private async Task<InvalidOperationException> FailureAsync(Process process, string stage, Exception? inner)
        {
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            var exit = process.HasExited ? $" with exit code {process.ExitCode}" : string.Empty;
            return new InvalidOperationException($"{FileName} exited{exit} while {stage}.{ErrorTail()}", inner);
        }

        private string ErrorTail()
        {
            lock (_errorLines)
            {
                return _errorLines.Count == 0 ? string.Empty : $" Its last output: {string.Join('\n', _errorLines).Trim()}";
            }
        }

        private void Stop()
        {
            if (_process is null)
            {
                return;
            }

            try
            {
                _process.Kill(entireProcessTree: true);
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }

            _process.Dispose();
            _process = null;
        }
    }
}
