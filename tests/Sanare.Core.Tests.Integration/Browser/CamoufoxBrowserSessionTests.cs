using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Integration.Browser;

public class CamoufoxBrowserSessionTests
{
    private static readonly Lazy<Task<bool>> Installed = new(() => CamoufoxBrowserSession.IsInstalledAsync());

    internal static async Task SkipUnlessInstalledAsync(CancellationToken cancellationToken) =>
        Assert.SkipUnless(
            await Installed.Value.WaitAsync(cancellationToken),
            "Camoufox is not installed (pip install \"camoufox[geoip]\" && python -m camoufox fetch).");

    [Fact]
    public async Task LaunchAsync_RunsSeveralBrowsersSideBySide()
    {
        var ct = TestContext.Current.CancellationToken;
        await SkipUnlessInstalledAsync(ct);

        await using var first = await CamoufoxBrowserSession.LaunchAsync(cancellationToken: ct);
        await using var second = await CamoufoxBrowserSession.LaunchAsync(cancellationToken: ct);

        Assert.Equal(BrowserProtocol.WebDriverBiDi, first.Protocol);
        Assert.NotEqual(first.BiDiPort, second.BiDiPort);
        Assert.NotEqual(first.DevToolsPort, second.DevToolsPort);
    }

    [Fact]
    public async Task AgentBrowser_DrivesCamoufoxOverWebDriverBiDiWithoutExposingAutomation()
    {
        var ct = TestContext.Current.CancellationToken;
        await SkipUnlessInstalledAsync(ct);
        var title = $"Sanare {Guid.NewGuid():N}";
        await using var site = StaticPageServer.StartWithTitle(title);
        await using var browser = await CamoufoxBrowserSession.LaunchAsync(cancellationToken: ct);
        var session = $"sanare-test-{Guid.NewGuid():N}";
        string[] Args(params string[] command) => ["--session", session, "--cdp", browser.Endpoint.ToString(), .. command];

        var open = await BrowserTools.RunAsync("agent-browser", Args("open", site.Url.ToString()), ct);
        Assert.SkipWhen(open is null, "agent-browser is not on PATH.");
        try
        {
            Assert.True(open.Value.ExitCode == 0, open.Value.Output);
            var read = await BrowserTools.RunAsync("agent-browser", Args("get", "title"), ct);
            var probe = await BrowserTools.RunAsync("agent-browser", Args("eval", "navigator.userAgent + ' webdriver=' + navigator.webdriver"), ct);

            Assert.Contains(title, read!.Value.Output, StringComparison.Ordinal);
            Assert.Contains("Firefox/", probe!.Value.Output, StringComparison.Ordinal);
            Assert.Contains("webdriver=false", probe.Value.Output, StringComparison.Ordinal);
        }
        finally
        {
            await BrowserTools.RunAsync("agent-browser", ["--session", session, "close"], CancellationToken.None);
        }
    }
}
