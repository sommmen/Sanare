using Microsoft.Playwright;
using Sanare.Core.Browser;

namespace Sanare.Core.Scripting;

/// <summary>
/// An in-process Playwright connection to a running <see cref="IBrowserSession"/>, opened lazily over CDP and shared by
/// every script run against that browser.
/// </summary>
internal sealed class PlaywrightConnection(IBrowserSession browser) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IPlaywright? _playwright;
    private IBrowser? _browser;

    /// <exception cref="NotSupportedException">The browser does not speak CDP, which Playwright for .NET needs to attach.</exception>
    public async Task<IBrowserContext> NewContextAsync()
    {
        if (browser.Protocol != BrowserProtocol.Cdp)
        {
            throw new NotSupportedException(
                $"Extraction scripts need a CDP browser; {browser.GetType().Name} speaks {browser.Protocol}. Use CloakBrowser, Scrapling or an external Chromium.");
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_browser is not { IsConnected: true })
            {
                await CloseAsync().ConfigureAwait(false);
                _playwright = await Playwright.CreateAsync().ConfigureAwait(false);
                _browser = await _playwright.Chromium.ConnectOverCDPAsync(browser.Endpoint.ToString()).ConfigureAwait(false);
            }

            return await _browser.NewContextAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    private async Task CloseAsync()
    {
        if (_browser is not null)
        {
            // Disconnecting from a CDP browser leaves the browser itself running; its session owns that.
            try
            {
                await _browser.DisposeAsync().ConfigureAwait(false);
            }
            catch (PlaywrightException)
            {
            }

            _browser = null;
        }

        _playwright?.Dispose();
        _playwright = null;
    }
}
