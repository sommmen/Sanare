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
    // Firefox only answers agent-browser when both the BiDi socket and the DevTools (RDP) server are up.
    private const string LaunchOptionsScript = """
        import json, os, sys, warnings
        warnings.simplefilter("ignore")
        from camoufox.utils import launch_options
        o = launch_options(headless=sys.argv[1] == "1", i_know_what_im_doing=True, addons=sys.argv[2:3])
        env = {k: str(v) for k, v in (o.get("env") or {}).items() if os.environ.get(k) != str(v)}
        print(json.dumps({"executable_path": str(o["executable_path"]), "env": env, "prefs": o.get("firefox_user_prefs") or {}}))
        """;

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
        var result = await BrowserTooling.RunAsync(
            python,
            addonDirectory is null ? ["-c", LaunchOptionsScript, headless ? "1" : "0"] : ["-c", LaunchOptionsScript, headless ? "1" : "0", addonDirectory],
            TimeSpan.FromSeconds(90),
            cancellationToken).ConfigureAwait(false);
        if (result is not { ExitCode: 0 })
        {
            throw new InvalidOperationException($"Camoufox is installed but could not generate launch options: {result?.Error.Trim()}");
        }

        try
        {
            var options = JsonSerializer.Deserialize<LaunchOptionsJson>(result.Output.Trim().Split('\n')[^1]);
            return options is { ExecutablePath: { Length: > 0 } path } && File.Exists(path)
                ? new LaunchOptions(path, options.Env ?? [], options.Prefs ?? [], headless)
                : throw new InvalidOperationException($"Camoufox reported a browser that does not exist: {options?.ExecutablePath}");
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"Camoufox returned unreadable launch options: {result.Output.Trim()}", exception);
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
    }
}
