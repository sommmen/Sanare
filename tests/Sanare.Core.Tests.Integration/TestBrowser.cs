using Sanare.Core.Browser;
using Sanare.Core.Tests.Integration.Browser;

namespace Sanare.Core.Tests.Integration;

/// <summary>Launches a CDP browser for script tests: CloakBrowser when licensed, otherwise Scrapling's Chromium.</summary>
internal static class TestBrowser
{
    /// <summary>Skips the calling test when neither browser is available, as in CI.</summary>
    public static async Task SkipUnlessAvailableAsync(CancellationToken cancellationToken)
    {
        if (await BrowserAvailability.IsAvailableAsync(BrowserBackend.CloakBrowser, cancellationToken))
        {
            return;
        }

        await BrowserAvailability.SkipUnlessAvailableAsync(BrowserBackend.Scrapling, cancellationToken);
    }

    public static async Task<IBrowserSession> LaunchAsync(CancellationToken cancellationToken) =>
        await BrowserAvailability.IsAvailableAsync(BrowserBackend.CloakBrowser, cancellationToken)
            ? await BrowserAvailability.LaunchCloakBrowserOrSkipAsync(cancellationToken)
            : await ScraplingBrowserSession.LaunchAsync(cancellationToken: cancellationToken);
}
