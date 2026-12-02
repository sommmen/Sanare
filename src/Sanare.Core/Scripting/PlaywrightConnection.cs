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
    private bool _disposed;

    /// <param name="cancellationToken">Abandons the wait for the connection; a connect already under way is not interrupted.</param>
    /// <exception cref="NotSupportedException">The browser does not speak CDP, which Playwright for .NET needs to attach.</exception>
    /// <exception cref="ObjectDisposedException">The connection has been disposed.</exception>
    public async Task<IBrowserContext> NewContextAsync(CancellationToken cancellationToken = default)
    {
        if (browser.Protocol != BrowserProtocol.Cdp)
        {
            throw new NotSupportedException(
                $"Extraction scripts need a CDP browser; {browser.GetType().Name} speaks {browser.Protocol}. Use CloakBrowser, Scrapling or an external Chromium.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_browser is not { IsConnected: true })
            {
                await CloseAsync().ConfigureAwait(false);
                _playwright = await Playwright.CreateAsync().ConfigureAwait(false);
                _browser = await _playwright.Chromium.ConnectOverCDPAsync(browser.Endpoint.ToString())
                    .WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return await _browser.NewContextAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // The semaphore is deliberately not disposed: late waiters must get ObjectDisposedException, not a torn-down gate.
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await CloseAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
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
