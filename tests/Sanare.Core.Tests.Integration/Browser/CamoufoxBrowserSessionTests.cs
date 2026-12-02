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
}
