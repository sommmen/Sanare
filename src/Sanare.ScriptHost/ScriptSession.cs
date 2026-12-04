using System.Text.Json;
using Microsoft.Playwright;

namespace Sanare.ScriptHost;

/// <summary>Runs one script in a fresh browser context of a browser reached over CDP.</summary>
internal static class ScriptSession
{
    private static readonly TimeSpan CleanupLimit = TimeSpan.FromSeconds(2);

    public static async Task<ScriptResponse> RunAsync(ScriptRequest request)
    {
        var errors = ScriptCompiler.Prepare(request.Script, out var prepared);
        if (errors.Count > 0)
        {
            return Failed(HostFailure.Compilation, $"The script does not compile:\n{string.Join('\n', errors)}");
        }

        var timeout = TimeSpan.FromMilliseconds(request.TimeoutMilliseconds);
        using var deadline = new CancellationTokenSource(timeout);
        IPlaywright? playwright = null;
        IBrowser? browser = null;
        IBrowserContext? context = null;
        try
        {
            try
            {
                playwright = await Playwright.CreateAsync().WaitAsync(deadline.Token).ConfigureAwait(false);
                browser = await playwright.Chromium.ConnectOverCDPAsync(request.Endpoint).WaitAsync(deadline.Token).ConfigureAwait(false);
                context = await browser.NewContextAsync().WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return Failed(HostFailure.Timeout, $"The browser did not open a page within {timeout.TotalSeconds:0} seconds.");
            }
            catch (Exception exception)
            {
                return Failed(HostFailure.Runtime, $"The browser could not open a page: {exception.Message}");
            }

            return await RunScriptAsync(context, prepared, request, timeout, deadline.Token).ConfigureAwait(false);
        }
        finally
        {
            await CleanUpAsync(playwright, browser, context).ConfigureAwait(false);
        }
    }

    private static async Task<ScriptResponse> RunScriptAsync(IBrowserContext context, Microsoft.CodeAnalysis.Scripting.Script<string> script, ScriptRequest request, TimeSpan timeout, CancellationToken deadline)
    {
        IResponse? navigation = null;
        try
        {
            var page = await context.NewPageAsync().WaitAsync(deadline).ConfigureAwait(false);
            page.SetDefaultTimeout((float)Math.Min(timeout.TotalMilliseconds, 15_000));
            page.Response += (_, response) =>
            {
                if (response.Frame == page.MainFrame && response.Request.IsNavigationRequest)
                {
                    navigation = response;
                }
            };
            var globals = new ScriptGlobals(page, request.Url, deadline);

            var state = await script.RunAsync(globals, cancellationToken: deadline)
                .WaitAsync(deadline).ConfigureAwait(false);
            return new ScriptResponse(state.ReturnValue, null, null, navigation?.Status, navigation?.Url);
        }
        catch (OperationCanceledException)
        {
            return Failed(HostFailure.Timeout, $"The script did not finish within {timeout.TotalSeconds:0} seconds.", navigation);
        }
        catch (Exception exception)
        {
            return Failed(HostFailure.Runtime, $"The script failed: {exception.GetType().Name}: {exception.Message}", navigation);
        }
    }

    private static ScriptResponse Failed(HostFailure failure, string message, IResponse? navigation = null) =>
        new(null, failure, message, navigation?.Status, navigation?.Url);

    // A context torn down by a crashed browser or a timed-out script throws on close; that must not replace the real outcome.
    private static async Task CleanUpAsync(IPlaywright? playwright, IBrowser? browser, IBrowserContext? context)
    {
        try
        {
            await CloseAsync().WaitAsync(CleanupLimit).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
        }

        try
        {
            playwright?.Dispose();
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
        }

        async Task CloseAsync()
        {
            if (context is not null)
            {
                await context.CloseAsync().ConfigureAwait(false);
            }

            if (browser is not null)
            {
                await browser.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
