namespace Sanare.Core.Browser;

/// <summary>The browser that backs an <see cref="IBrowserSession"/>.</summary>
public enum BrowserBackend
{
    /// <summary>CloakBrowser when a license key is set and it launches, otherwise Scrapling's Chromium.</summary>
    Auto,

    /// <summary>CloakBrowser only; see <see cref="CloakBrowserSession"/>.</summary>
    CloakBrowser,

    /// <summary>Scrapling's Chromium only; see <see cref="ScraplingBrowserSession"/>.</summary>
    Scrapling,
}

/// <summary>Launches a DevTools-enabled browser, falling back from CloakBrowser to Scrapling.</summary>
public static class BrowserLauncher
{
    /// <summary>The environment variable selecting the backend: <c>auto</c> (default), <c>cloakbrowser</c> or <c>scrapling</c>.</summary>
    public const string BackendVariable = "SANARE_BROWSER";

    /// <summary>The environment variable CloakBrowser reads its license key from.</summary>
    public const string CloakBrowserLicenseVariable = "CLOAKBROWSER_LICENSE_KEY";

    /// <summary>Reads the backend from <c>SANARE_BROWSER</c>.</summary>
    /// <exception cref="InvalidOperationException">The variable holds an unknown backend name.</exception>
    public static BrowserBackend BackendFromEnvironment() => ParseBackend(Environment.GetEnvironmentVariable(BackendVariable));

    /// <summary>Launches a browser on <paramref name="backend"/>.</summary>
    /// <remarks>
    /// With <see cref="BrowserBackend.Auto"/>, CloakBrowser is tried first when <c>CLOAKBROWSER_LICENSE_KEY</c> is set; if it
    /// is missing or fails to launch (for example because the free tier's single session is taken), Scrapling's Chromium is
    /// launched instead.
    /// </remarks>
    public static async Task<IBrowserSession> LaunchAsync(
        BrowserBackend backend = BrowserBackend.Auto,
        bool headless = true,
        CancellationToken cancellationToken = default)
    {
        switch (backend)
        {
            case BrowserBackend.CloakBrowser:
                return await CloakBrowserSession.LaunchAsync(headless, cancellationToken).ConfigureAwait(false);
            case BrowserBackend.Scrapling:
                return await ScraplingBrowserSession.LaunchAsync(headless, cancellationToken: cancellationToken).ConfigureAwait(false);
            case BrowserBackend.Auto:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(backend), backend, null);
        }

        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(CloakBrowserLicenseVariable)))
        {
            try
            {
                return await CloakBrowserSession.LaunchAsync(headless, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                try
                {
                    return await ScraplingBrowserSession.LaunchAsync(headless, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                catch (Exception fallback) when (fallback is not OperationCanceledException)
                {
                    throw new AggregateException("Neither CloakBrowser nor Scrapling's Chromium could be launched.", exception, fallback);
                }
            }
        }

        return await ScraplingBrowserSession.LaunchAsync(headless, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    internal static BrowserBackend ParseBackend(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        null or "" or "AUTO" => BrowserBackend.Auto,
        "CLOAKBROWSER" or "CLOAK" => BrowserBackend.CloakBrowser,
        "SCRAPLING" => BrowserBackend.Scrapling,
        _ => throw new InvalidOperationException($"Unknown {BackendVariable} value '{value}'; use auto, cloakbrowser or scrapling."),
    };
}
