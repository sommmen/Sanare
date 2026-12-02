namespace Sanare.Core.Browser;

/// <summary>The remote-control protocol a browser session exposes.</summary>
public enum BrowserProtocol
{
    /// <summary>Chrome DevTools Protocol, spoken by Chromium-based browsers and Lightpanda.</summary>
    Cdp,

    /// <summary>WebDriver BiDi with the Firefox DevTools server, spoken by Firefox-based browsers such as Camoufox.</summary>
    WebDriverBiDi,
}

/// <summary>A running browser that out-of-process tools such as agent-browser and Playwright can attach to.</summary>
public interface IBrowserSession : IAsyncDisposable
{
    /// <summary>Gets the protocol <see cref="Endpoint"/> speaks.</summary>
    BrowserProtocol Protocol { get; }

    /// <summary>
    /// Gets the endpoint to attach to: for CDP the DevTools HTTP endpoint such as <c>http://127.0.0.1:9222</c>, which
    /// <c>agent-browser connect</c> and Playwright's <c>connect_over_cdp</c> accept; for WebDriver BiDi the
    /// <c>ws://</c> URL that agent-browser's <c>--cdp</c> accepts.
    /// </summary>
    Uri Endpoint { get; }
}
