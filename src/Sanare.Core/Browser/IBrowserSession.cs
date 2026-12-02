using Microsoft.Playwright;

namespace Sanare.Core.Browser;

/// <summary>A running Chromium browser that exposes a Chrome DevTools Protocol endpoint for out-of-process tools.</summary>
public interface IBrowserSession : IAsyncDisposable
{
    /// <summary>Gets the loopback port the browser's DevTools endpoint listens on.</summary>
    int CdpPort { get; }

    /// <summary>Gets the DevTools HTTP endpoint, for example <c>http://127.0.0.1:9222</c>.</summary>
    Uri CdpEndpoint { get; }

    /// <summary>Opens an isolated browser context (own cookies and storage) for in-process Playwright use.</summary>
    Task<IBrowserContext> NewContextAsync();
}
