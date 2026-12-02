using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Sanare.Core.Browser;

/// <summary>
/// A running <see href="https://camoufox.com">Camoufox</see> (stealth Firefox) that agent-browser drives over
/// WebDriver BiDi. Like Scrapling it needs no license and any number can run side by side, and it is a Gecko engine,
/// so Sanare does not depend on Chromium alone.
/// </summary>
/// <remarks>
/// The executable, the generated fingerprint (passed as <c>CAMOU_CONFIG_*</c> environment variables) and the Firefox
/// preferences all come from the <c>camoufox</c> Python package on the Python in <c>SANARE_PYTHON</c>
/// (<c>pip install "camoufox[geoip]"</c> then <c>python -m camoufox fetch</c>). Each launch gets a fresh fingerprint.
/// Playwright drives Camoufox through its own Juggler pipe rather than an endpoint, so attach with agent-browser.
/// </remarks>
public sealed class CamoufoxBrowserSession : IBrowserSession
{
    // Firefox only answers agent-browser when both the BiDi socket and the DevTools (RDP) server are up.
    private const string LaunchOptionsScript = """
        import json, os, sys, warnings
        warnings.simplefilter("ignore")
        from camoufox.utils import launch_options
        o = launch_options(headless=sys.argv[1] == "1", i_know_what_im_doing=True)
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

    private CamoufoxBrowserSession(Process process, string profileDir, int bidiPort, int devToolsPort)
    {
        _process = process;
        _profileDir = profileDir;
        BiDiPort = bidiPort;
        DevToolsPort = devToolsPort;
    }

    /// <summary>Gets the loopback port of the WebDriver BiDi socket.</summary>
    public int BiDiPort { get; }

    /// <summary>Gets the loopback port of the Firefox DevTools (RDP) server.</summary>
    public int DevToolsPort { get; }

    /// <inheritdoc />
    public BrowserProtocol Protocol => BrowserProtocol.WebDriverBiDi;

    /// <inheritdoc />
    public Uri Endpoint => BuildEndpoint(BiDiPort, DevToolsPort);

    /// <summary>Launches Camoufox with WebDriver BiDi and DevTools servers on free loopback ports.</summary>
    /// <exception cref="InvalidOperationException">Camoufox is not installed or never opened its remote endpoints.</exception>
    public static async Task<CamoufoxBrowserSession> LaunchAsync(bool headless = true, CancellationToken cancellationToken = default)
    {
        var options = await TryGetLaunchOptionsAsync(headless, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                "Camoufox was not found. Run 'pip install \"camoufox[geoip]\"' and 'python -m camoufox fetch' "
                + $"on the Python in {PythonRunner.PythonVariable}.");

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

        try
        {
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
            return new CamoufoxBrowserSession(process, profileDir, bidiPort, devToolsPort);
        }
        catch
        {
            await BrowserProcess.StopAsync(process, profileDir).ConfigureAwait(false);
            throw;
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

    /// <summary>Returns whether the <c>camoufox</c> Python package and its browser are installed.</summary>
    public static async Task<bool> IsInstalledAsync(CancellationToken cancellationToken = default) =>
        await TryGetLaunchOptionsAsync(headless: true, cancellationToken).ConfigureAwait(false) is not null;

    /// <summary>Closes the browser and deletes its temporary profile.</summary>
    public async ValueTask DisposeAsync() => await BrowserProcess.StopAsync(_process, _profileDir).ConfigureAwait(false);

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

    private static async Task<LaunchOptions?> TryGetLaunchOptionsAsync(bool headless, CancellationToken cancellationToken)
    {
        var script = $"import sys; sys.argv = ['', '{(headless ? 1 : 0)}']\n" + LaunchOptionsScript;
        var output = await PythonRunner.TryRunAsync(script, TimeSpan.FromSeconds(90), cancellationToken).ConfigureAwait(false);
        if (output is null)
        {
            return null;
        }

        try
        {
            var options = JsonSerializer.Deserialize<LaunchOptionsJson>(output.Trim().Split('\n')[^1]);
            return options is { ExecutablePath: { Length: > 0 } path } && File.Exists(path)
                ? new LaunchOptions(path, options.Env ?? [], options.Prefs ?? [])
                : null;
        }
        catch (JsonException)
        {
            return null;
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

    private sealed record LaunchOptions(string ExecutablePath, IReadOnlyDictionary<string, string> Env, IReadOnlyDictionary<string, JsonElement> Prefs);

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
