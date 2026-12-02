using CloakBrowser;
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

        await BrowserTools.SkipUnlessInstalledAsync(cancellationToken);
    }

    public static async Task<IBrowserSession> LaunchAsync(CancellationToken cancellationToken)
    {
        if (!HasCloakBrowser)
        {
            return await BrowserLauncher.LaunchAsync(BrowserBackend.Scrapling, cancellationToken: cancellationToken);
        }

        // The free CloakBrowser key has one seat, and a browser that just closed can hold it for a short while.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await CloakBrowserSession.LaunchAsync(cancellationToken: cancellationToken);
            }
            catch (CloakBrowserLicenseError) when (attempt < 6)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            }
        }
    }

    private static bool HasCloakBrowser =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(BrowserLauncher.CloakBrowserLicenseVariable));
}
