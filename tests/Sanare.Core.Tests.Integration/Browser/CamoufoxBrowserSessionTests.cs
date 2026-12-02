using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Integration.Browser;

public class CamoufoxBrowserSessionTests
{
    internal static Task SkipUnlessInstalledAsync(CancellationToken cancellationToken) =>
        BrowserAvailability.SkipUnlessAvailableAsync(BrowserBackend.Camoufox, cancellationToken);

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
