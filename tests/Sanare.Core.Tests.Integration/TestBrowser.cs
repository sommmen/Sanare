using Sanare.Core.Browser;
using Sanare.Core.Tests.Integration.Browser;

namespace Sanare.Core.Tests.Integration;

/// <summary>Launches whichever stealth browser this machine has: CloakBrowser when licensed, otherwise Scrapling's Chromium.</summary>
internal static class TestBrowser
{
    /// <summary>Skips the calling test when neither browser is available, as in CI.</summary>
    public static async Task SkipUnlessAvailableAsync(CancellationToken cancellationToken)
    {
        if (HasCloakBrowser)
        {
            return;
        }

        await ScraplingChromium.SkipUnlessInstalledAsync(cancellationToken);
    }

    public static Task<IBrowserSession> LaunchAsync(CancellationToken cancellationToken) =>
        BrowserLauncher.LaunchAsync(
            HasCloakBrowser ? BrowserBackend.CloakBrowser : BrowserBackend.Scrapling,
            cancellationToken: cancellationToken);

    private static bool HasCloakBrowser =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(BrowserLauncher.CloakBrowserLicenseVariable));
}
