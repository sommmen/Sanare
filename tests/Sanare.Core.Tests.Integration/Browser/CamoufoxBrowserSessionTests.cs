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

        var launches = new[] { CamoufoxBrowserSession.LaunchAsync(cancellationToken: ct), CamoufoxBrowserSession.LaunchAsync(cancellationToken: ct) };
        try
        {
            await Task.WhenAll(launches);
        }
        catch
        {
            foreach (var launch in launches.Where(launch => launch.IsCompletedSuccessfully))
            {
                await (await launch).DisposeAsync();
            }

            throw;
        }

        await using var first = await launches[0];
        await using var second = await launches[1];

        Assert.Equal(BrowserProtocol.WebDriverBiDi, first.Protocol);
        Assert.NotEqual(first.BiDiPort, second.BiDiPort);
        Assert.NotEqual(first.DevToolsPort, second.DevToolsPort);
    }
}
