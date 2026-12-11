using System.Collections.Concurrent;
using Microsoft.Playwright;

namespace Sanare.ScriptHost;

/// <summary>
/// Paces the page navigations of a browser that cannot be throttled from outside, such as Lightpanda, whose pages belong to the
/// connection that opened them: each document request asks the host application's gate for its host's turn, and each document
/// response is reported back, exactly as a script's <c>Http</c> call is.
/// </summary>
internal sealed class NavigationPacing(IHttpGate gate, CancellationToken cancellationToken)
{
    // Marks a response this class answered itself, which the site never sent and so must not be reported.
    private const string LocalHeader = "x-sanare-paced";

    private readonly ConcurrentBag<Task> _reports = [];

    public async Task RouteAsync(IRoute route)
    {
        try
        {
            if (await RefusalAsync(route.Request).ConfigureAwait(false) is { } refused)
            {
                await route.FulfillAsync(new RouteFulfillOptions
                {
                    Status = 429,
                    Headers = new Dictionary<string, string> { [LocalHeader] = "1", ["Content-Type"] = "text/html; charset=utf-8" },
                    Body = $"<!doctype html><html><head><title>429 Rate limited</title></head><body><h1>429 Rate limited</h1><p>{System.Net.WebUtility.HtmlEncode(refused)}</p></body></html>",
                }).ConfigureAwait(false);
                return;
            }

            await route.ContinueAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is PlaywrightException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            // The page closed, the run ended, or the gate is gone: do not leave the request held.
            try
            {
                await route.AbortAsync().ConfigureAwait(false);
            }
            catch (Exception abort) when (abort is PlaywrightException or OperationCanceledException or IOException)
            {
            }
        }
    }

    public void Report(IResponse response)
    {
        // An iframe is paced on the way out but not reported: the broker turns any throttle status into a sticky block that fails the whole run.
        if (response.Request.IsNavigationRequest && response.Frame.ParentFrame is null && Uri.TryCreate(response.Url, UriKind.Absolute, out var url) && url.Scheme is "http" or "https")
        {
            _reports.Add(ReportAsync(response, url));
        }
    }

    public async Task CompleteAsync() => await Task.WhenAll(_reports).ConfigureAwait(false);

    private async Task<string?> RefusalAsync(IRequest request) =>
        request.IsNavigationRequest && Uri.TryCreate(request.Url, UriKind.Absolute, out var url) && url.Scheme is "http" or "https"
            ? await gate.AdmitAsync(url, cancellationToken).ConfigureAwait(false)
            : null;

    private async Task ReportAsync(IResponse response, Uri url)
    {
        try
        {
            var headers = new Dictionary<string, string>(await response.AllHeadersAsync().ConfigureAwait(false), StringComparer.OrdinalIgnoreCase);
            if (!headers.ContainsKey(LocalHeader))
            {
                await gate.ReportAsync(url, response.Status, headers, string.Empty, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is PlaywrightException or OperationCanceledException or IOException)
        {
            // The page closed before the response could be read; the limiter simply never hears of it.
        }
    }
}
