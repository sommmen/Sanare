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

    private const string EchoWorker = """
        import os, sys, time
        print("loading", file=sys.stderr, flush=True)
        print("ready", flush=True)
        for line in sys.stdin:
            if "slow" in line:
                print("stuck on " + line.strip(), file=sys.stderr, flush=True)
                time.sleep(60)
            if "die" in line:
                print("crashed", file=sys.stderr, flush=True)
                sys.exit(3)
            print(f"{os.getpid()} {line.strip()}", flush=True)
        """;

    [Fact]
    public async Task LaunchOptionsWorker_AnswersEveryRequestFromOneInterpreter()
    {
        await using var worker = await StartWorkerAsync(EchoWorker);
        var ct = TestContext.Current.CancellationToken;

        var requests = new List<Task<string>>();
        for (var i = 0; i < 4; i++)
        {
            requests.Add(worker.RequestAsync($"request {i}", ct));
        }

        var replies = await Task.WhenAll(requests);

        Assert.Single(replies.Select(reply => reply.Split(' ')[0]).Distinct());
        Assert.Equal(["request 0", "request 1", "request 2", "request 3"], replies.Select(reply => reply[(reply.IndexOf(' ') + 1)..]).Order());
    }

    [Fact]
    public async Task LaunchOptionsWorker_NamesTheStageAndOutputOnTimeoutAndRestartsAfterwards()
    {
        await using var worker = await StartWorkerAsync(EchoWorker, requestTimeout: TimeSpan.FromSeconds(2));
        var ct = TestContext.Current.CancellationToken;
        var before = (await worker.RequestAsync("warm", ct)).Split(' ')[0];

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RequestAsync("slow", ct));

        Assert.Contains("while generating launch options", failure.Message, StringComparison.Ordinal);
        Assert.Contains("stuck on slow", failure.Message, StringComparison.Ordinal);
        Assert.NotEqual(before, (await worker.RequestAsync("again", ct)).Split(' ')[0]);
    }

    [Fact]
    public async Task LaunchOptionsWorker_ReportsTheExitCodeAndOutputWhenTheInterpreterDies()
    {
        await using var worker = await StartWorkerAsync(EchoWorker);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RequestAsync("die", TestContext.Current.CancellationToken));

        Assert.Contains("exit code 3", failure.Message, StringComparison.Ordinal);
        Assert.Contains("crashed", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LaunchOptionsWorker_NamesTheStartupStageWhenTheInterpreterNeverGetsReady()
    {
        await using var worker = await StartWorkerAsync("import sys, time\nprint('importing', file=sys.stderr, flush=True)\ntime.sleep(60)", startTimeout: TimeSpan.FromSeconds(2));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RequestAsync("{}", TestContext.Current.CancellationToken));

        Assert.Contains("while loading the camoufox package and its fingerprint model", failure.Message, StringComparison.Ordinal);
        Assert.Contains("importing", failure.Message, StringComparison.Ordinal);
    }

    private static async Task<CamoufoxBrowserSession.LaunchOptionsWorker> StartWorkerAsync(string script, TimeSpan? startTimeout = null, TimeSpan? requestTimeout = null)
    {
        if (await BrowserTooling.RunAsync(BrowserTooling.Python, ["--version"], TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken) is not { ExitCode: 0 })
        {
            Assert.Skip($"{BrowserTooling.Python} is not available.");
        }

        return new CamoufoxBrowserSession.LaunchOptionsWorker(
            BrowserTooling.Python,
            ["-c", script],
            startTimeout ?? TimeSpan.FromSeconds(30),
            requestTimeout ?? TimeSpan.FromSeconds(30));
    }
}
