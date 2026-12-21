using System.Text.Json;
using Microsoft.Playwright;

namespace Sanare.ScriptHost;

/// <summary>Runs one script in a fresh browser context of a browser reached over CDP, or of a Firefox it launches itself.</summary>
internal static class ScriptSession
{
    private static readonly TimeSpan CleanupLimit = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan InspectLimit = TimeSpan.FromSeconds(2);

    private static readonly HttpClient Http = new();

    private static readonly TimeSpan ExtensionStartLimit = TimeSpan.FromSeconds(30);

    public static async Task<ScriptResponse> RunAsync(ScriptRequest request, IHttpGate gate)
    {
        var errors = ScriptCompiler.Prepare(request.Script, out var prepared, offline: request.Fixture is not null);
        if (errors.Count > 0)
        {
            return Failed(HostFailure.Compilation, $"The script does not compile:\n{string.Join('\n', errors)}");
        }

        if (request.Fixture is not null && request.Firefox is not null)
        {
            return Failed(HostFailure.Runtime, "Fixture replay needs a CDP browser; a launched Firefox is not supported.");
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
                context = await browser.NewContextAsync(ContextOptions(request))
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

            return await RunScriptAsync(context, prepared, request, gate, timeout, deadline.Token).ConfigureAwait(false);
        }
        finally
        {
            await CleanUpAsync(playwright, browser, context).ConfigureAwait(false);
        }
    }

    private static BrowserNewContextOptions? ContextOptions(ScriptRequest request) => request switch
    {
        { Fixture: not null } => new BrowserNewContextOptions { ServiceWorkers = ServiceWorkerPolicy.Block },
        { Firefox: not null } => new BrowserNewContextOptions { ViewportSize = ViewportSize.NoViewport },
        _ => null,
    };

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

    private static async Task<ScriptResponse> RunScriptAsync(IBrowserContext context, Microsoft.CodeAnalysis.Scripting.Script<string> script, ScriptRequest request, IHttpGate gate, TimeSpan timeout, CancellationToken deadline)
    {
        var router = request.Fixture is { } fixture ? new FixtureRouter(fixture) : null;
        var response = await RunScriptAsync(context, script, request, gate, router, timeout, deadline).ConfigureAwait(false);
        return router is null ? response : response with { AbortedRequests = router.AbortedRequests, OfflineBlocked = router.OfflineBlocked };
    }

    private static async Task<ScriptResponse> RunScriptAsync(IBrowserContext context, Microsoft.CodeAnalysis.Scripting.Script<string> script, ScriptRequest request, IHttpGate gate, FixtureRouter? router, TimeSpan timeout, CancellationToken deadline)
    {
        IResponse? navigation = null;
        IPage? page = null;
        NavigationPacing? pacing = null;
        try
        {
            pacing = router is null && request.PaceNavigations ? new NavigationPacing(gate, deadline) : null;
            await RouteContextAsync(context, router, pacing, deadline).ConfigureAwait(false);

            page = await context.NewPageAsync().WaitAsync(deadline).ConfigureAwait(false);
            if (request.Firefox is { } firefox)
            {
                await WaitForThrottleExtensionAsync(page, firefox.GateUrl, deadline).ConfigureAwait(false);
            }

            var requestTimeout = timeout.TotalMilliseconds is > 0 and < 15_000 ? (float)timeout.TotalMilliseconds : 15_000f;
            page.SetDefaultTimeout(requestTimeout);
            page.Response += (_, response) =>
            {
                if (response.Frame == page.MainFrame && response.Request.IsNavigationRequest)
                {
                    navigation = response;
                }
            };
            var http = router is null
                ? new ScriptHttp((url, maxBytes, token) => FetchAsync(context, url, maxBytes, requestTimeout, token), gate, deadline)
                : ScriptHttp.Offline(router, deadline);
            var globals = new ScriptGlobals(page, request.Url, deadline, http, request.Inputs ?? EmptyInputs(), new ScriptFiles(request.Files ?? []));

            var state = await script.RunAsync(globals, cancellationToken: deadline)
                .WaitAsync(deadline).ConfigureAwait(false);
            await CompleteAsync(pacing).ConfigureAwait(false);
            return await WithNavigationAsync(new ScriptResponse(state.ReturnValue, null, null, null, null), request, page, navigation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await CompleteAsync(pacing).ConfigureAwait(false);
            return await WithNavigationAsync(Failed(HostFailure.Timeout, $"The script did not finish within {timeout.TotalSeconds:0} seconds."), request, page, navigation).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await CompleteAsync(pacing).ConfigureAwait(false);
            return await WithNavigationAsync(Failed(HostFailure.Runtime, $"The script failed: {exception.GetType().Name}: {exception.Message}"), request, page, navigation).ConfigureAwait(false);
        }
    }

    private static async Task RouteContextAsync(IBrowserContext context, FixtureRouter? router, NavigationPacing? pacing, CancellationToken deadline)
    {
        if (router is not null)
        {
            await context.RouteAsync(static _ => true, router.RouteAsync).WaitAsync(deadline).ConfigureAwait(false);
            await context.RouteWebSocketAsync(static _ => true, route => _ = router.RouteWebSocketAsync(route)).WaitAsync(deadline).ConfigureAwait(false);
        }
        else if (pacing is not null)
        {
            await context.RouteAsync("**/*", pacing.RouteAsync).WaitAsync(deadline).ConfigureAwait(false);
            context.Response += (_, response) => pacing.Report(response);
        }
    }
    private static JsonElement EmptyInputs()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }

    // Redirects are followed by ScriptHttp itself so every hop is paced on its own host; the context shares the page's cookies.
    private static async Task<HttpFetch> FetchAsync(IBrowserContext context, Uri url, int maxBytes, float timeout, CancellationToken cancellationToken)
    {
        var response = await context.APIRequest.GetAsync(url.AbsoluteUri, new APIRequestContextOptions { MaxRedirects = 0, FailOnStatusCode = false, Timeout = timeout })
            .WaitAsync(cancellationToken).ConfigureAwait(false);
        await using (response.ConfigureAwait(false))
        {
            var headers = new Dictionary<string, string>(response.Headers, StringComparer.OrdinalIgnoreCase);
            // Best effort: a chunked or compressed response has no usable length, and Playwright buffers the whole body before it can be measured.
            if (headers.TryGetValue("content-length", out var length) && long.TryParse(length, out var size) && size > maxBytes)
            {
                throw new InvalidOperationException($"The response from {url} is larger than {maxBytes} bytes.");
            }

            var body = await response.BodyAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            return new HttpFetch(response.Status, headers, body);
        }
    }

    // The application must have heard of every navigation's response before the run's outcome is judged.
    private static async Task CompleteAsync(NavigationPacing? pacing)
    {
        if (pacing is not null)
        {
            await TryAsync(async () =>
            {
                await pacing.CompleteAsync().WaitAsync(CleanupLimit).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
        }
    }

    private static ScriptResponse Failed(HostFailure failure, string message) => new(null, failure, message, null, null);

    // A challenge page is judged by what the page showed when the script ended, so the script's failure or output is kept and the page is read on top of it.
    private static async Task<ScriptResponse> WithNavigationAsync(ScriptResponse response, ScriptRequest request, IPage? page, IResponse? navigation)
    {
        response = await WithNavigationCoreAsync(response, request, page, navigation).ConfigureAwait(false);
        if (!request.CaptureHtml || request.Fixture is not null || page is null)
        {
            return response;
        }

        using var limit = new CancellationTokenSource(InspectLimit);
        var token = limit.Token;
        var html = await TryAsync(async () => await page.ContentAsync().WaitAsync(token).ConfigureAwait(false)).ConfigureAwait(false);
        return html is { Length: <= ScriptProtocol.PageHtmlLimit } ? response with { PageHtml = html } : response;
    }

    private static async Task<ScriptResponse> WithNavigationCoreAsync(ScriptResponse response, ScriptRequest request, IPage? page, IResponse? navigation)
    {
        if (navigation is null)
        {
            return response;
        }

        response = response with { NavigationStatus = navigation.Status, NavigationUrl = navigation.Url };
        if (!request.InspectNavigation)
        {
            return response;
        }

        using var limit = new CancellationTokenSource(InspectLimit);
        var token = limit.Token;
        var headers = await TryAsync(async () => await navigation.AllHeadersAsync().WaitAsync(token).ConfigureAwait(false)).ConfigureAwait(false);
        var title = page is null ? null : await TryAsync(async () => await page.TitleAsync().WaitAsync(token).ConfigureAwait(false)).ConfigureAwait(false);
        var text = page is null ? null : await TryAsync(async () => await page.Locator("body").InnerTextAsync(new LocatorInnerTextOptions { Timeout = (float)InspectLimit.TotalMilliseconds }).WaitAsync(token).ConfigureAwait(false)).ConfigureAwait(false);
        return response with
        {
            NavigationHeaders = headers,
            PageTitle = title,
            PageText = text is { Length: > ScriptProtocol.PageTextLimit } ? TruncatePageText(text) : text,
        };
    }

    private static string TruncatePageText(string text)
    {
        var length = ScriptProtocol.PageTextLimit;
        return text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];
    }

    // The page may be closed or navigating away when the run ends; what could not be read is simply missing.
    private static async Task<T?> TryAsync<T>(Func<Task<T>> read)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            return default;
        }
    }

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
