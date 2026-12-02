using System.Text.Json;
using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Unit.Browser;

public class CamoufoxBrowserSessionTests
{
    [Fact]
    public void BuildEndpoint_PointsAgentBrowserAtBothBiDiAndTheDevToolsServer() =>
        Assert.Equal(new Uri("ws://127.0.0.1:53146/session?devtools=6011"), CamoufoxBrowserSession.BuildEndpoint(53146, 6011));

    [Theory]
    [InlineData("""{ "ws_host": "127.0.0.1", "ws_port": 53146 }""", 53146)]
    [InlineData("""{ "ws_host": "127.0.0.1" }""", null)]
    [InlineData("""{ "ws_host": "127.0.0.1", "ws_po""", null)]
    [InlineData("""{ "ws_port": 0 }""", null)]
    public void ParseBiDiPort_ReadsTheWsPort(string json, int? expected) =>
        Assert.Equal(expected, CamoufoxBrowserSession.ParseBiDiPort(json));

    [Fact]
    public void BuildArguments_LetsFirefoxPickTheBiDiPortAndUsesAnIsolatedProfile()
    {
        var args = CamoufoxBrowserSession.BuildArguments("/tmp/profile", 6011, headless: true);

        Assert.Contains("--remote-debugging-port=0", args);
        Assert.Equal("6011", args[args.ToList().IndexOf("--start-debugger-server") + 1]);
        Assert.Equal("/tmp/profile", args[args.ToList().IndexOf("--profile") + 1]);
        Assert.Contains("--headless", args);
        Assert.DoesNotContain("--headless", CamoufoxBrowserSession.BuildArguments("/tmp/profile", 6011, headless: false));
    }

    [Fact]
    public void BuildUserJs_KeepsCamoufoxPrefsAndForcesTheRemoteDebuggingPrefs()
    {
        var prefs = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{ "intl.locale.requested": "en-US", "webgl.enable-webgl2": true, "devtools.debugger.prompt-connection": true }""")!;

        var userJs = CamoufoxBrowserSession.BuildUserJs(prefs);

        Assert.Contains("""user_pref("intl.locale.requested", "en-US");""", userJs, StringComparison.Ordinal);
        Assert.Contains("""user_pref("webgl.enable-webgl2", true);""", userJs, StringComparison.Ordinal);
        Assert.Contains("""user_pref("devtools.debugger.remote-enabled", true);""", userJs, StringComparison.Ordinal);
        Assert.Contains("""user_pref("devtools.debugger.prompt-connection", false);""", userJs, StringComparison.Ordinal);
        Assert.DoesNotContain("""user_pref("devtools.debugger.prompt-connection", true);""", userJs, StringComparison.Ordinal);
    }
}
