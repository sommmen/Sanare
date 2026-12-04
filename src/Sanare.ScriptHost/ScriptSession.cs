using System.Text.Json;
using Microsoft.Playwright;

namespace Sanare.ScriptHost;

/// <summary>Runs one script in a fresh browser context of a browser reached over CDP, or of a Firefox it launches itself.</summary>
internal static class ScriptSession
{
    private static readonly TimeSpan CleanupLimit = TimeSpan.FromSeconds(2);

    private static readonly HttpClient Http = new();

    private static readonly TimeSpan ExtensionStartLimit = TimeSpan.FromSeconds(30);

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
                browser = await OpenBrowserAsync(playwright, request, deadline.Token).ConfigureAwait(false);
                context = await browser.NewContextAsync(request.Firefox is null ? null : new BrowserNewContextOptions { ViewportSize = ViewportSize.NoViewport })
                    .WaitAsync(deadline.Token).ConfigureAwait(false);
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

    private static async Task<IBrowser> OpenBrowserAsync(IPlaywright playwright, ScriptRequest request, CancellationToken deadline)
    {
        if (request.Firefox is not { } firefox)
        {
            return await playwright.Chromium.ConnectOverCDPAsync(request.Endpoint!).WaitAsync(deadline).ConfigureAwait(false);
        }

        return await playwright.Firefox.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = firefox.ExecutablePath,
            Headless = firefox.Headless,
            Env = LaunchEnvironment(firefox.Env),
            FirefoxUserPrefs = firefox.Prefs.ToDictionary(pair => pair.Key, pair => PrefValue(pair.Value)),
            Timeout = 0,
        }).WaitAsync(deadline).ConfigureAwait(false);
    }

    // Firefox starts the extension only once the first page exists, and a navigation before that would skip the rate limiter.
    private static async Task WaitForThrottleExtensionAsync(IPage page, string gateUrl, CancellationToken deadline)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(deadline);
        limit.CancelAfter(ExtensionStartLimit);
        var nonce = Guid.NewGuid().ToString("N");
        var gate = gateUrl.TrimEnd('/');
        try
        {
            while (true)
            {
                await page.GotoAsync($"{gate}/handshake?handshake={nonce}").WaitAsync(limit.Token).ConfigureAwait(false);
                if (await Http.GetStringAsync($"{gate}/acked?nonce={nonce}", limit.Token).ConfigureAwait(false) == "1")
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(200), limit.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!deadline.IsCancellationRequested)
        {
            throw new InvalidOperationException($"The browser's rate-limit extension did not start within {ExtensionStartLimit.TotalSeconds:0} seconds.");
        }
    }

    // Playwright replaces the browser's environment rather than extending it, and Firefox needs the host's own variables too.
    private static Dictionary<string, string> LaunchEnvironment(IReadOnlyDictionary<string, string> extra)
    {
        var environment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => (string?)entry.Value ?? string.Empty);
        foreach (var (name, value) in extra)
        {
            environment[name] = value;
        }

        return environment;
    }

    private static object PrefValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when value.TryGetInt32(out var number) => number,
        JsonValueKind.Number when value.TryGetInt64(out var number) => number,
        JsonValueKind.Number => value.GetDouble(),
        JsonValueKind.String => value.GetString()!,
        _ => throw new InvalidOperationException($"A Firefox pref value of kind {value.ValueKind} is not supported; use a boolean, number or string."),
    };

    private static async Task<ScriptResponse> RunScriptAsync(IBrowserContext context, Microsoft.CodeAnalysis.Scripting.Script<string> script, ScriptRequest request, TimeSpan timeout, CancellationToken deadline)
    {
        IResponse? navigation = null;
        try
        {
            var page = await context.NewPageAsync().WaitAsync(deadline).ConfigureAwait(false);
            if (request.Firefox is { } firefox)
            {
                await WaitForThrottleExtensionAsync(page, firefox.GateUrl, deadline).ConfigureAwait(false);
            }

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
