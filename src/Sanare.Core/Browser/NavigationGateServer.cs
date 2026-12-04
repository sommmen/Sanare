using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using Sanare.Core.Throttling;

namespace Sanare.Core.Browser;

/// <summary>
/// A loopback HTTP endpoint the Firefox throttle extension asks before each navigation. It is the Firefox counterpart of
/// the CDP <c>Fetch</c> handler: <c>admit</c> holds a navigation until its host's turn, <c>response</c> reports a status,
/// and <c>limited</c> is the 429 page a refused navigation is redirected to. <c>handshake</c> and <c>acked</c> let a
/// client check that the extension is live: it navigates to <c>handshake</c> and waits for the extension to <c>ack</c> it. A random path prefix keeps web pages and
/// other local processes from calling it.
/// </summary>
internal sealed class NavigationGateServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly HostRateLimiter _limiter;
    private readonly string _prefix;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _acknowledged = new();

    private NavigationGateServer(HostRateLimiter limiter, int port, string token)
    {
        _limiter = limiter;
        _prefix = $"/{token}";
        BaseUri = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}{_prefix}");
        _listener.Prefixes.Add($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/");
        _listener.Start();
        _loop = AcceptLoopAsync();
    }

    /// <summary>Gets the address the extension calls; it ends with the secret path segment.</summary>
    public Uri BaseUri { get; }


    public static NavigationGateServer Start(HostRateLimiter limiter) =>
        new(limiter, DevTools.FreeLoopbackPort(), Convert.ToHexString(RandomNumberGenerator.GetBytes(16)));

    public async ValueTask DisposeAsync()
    {
        // Releases held navigations: they are admitted rather than left hanging.
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Close();
        await _loop.ConfigureAwait(false);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            _ = HandleAsync(context);
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        try
        {
            await RespondAsync(context).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException or FormatException)
        {
        }
        finally
        {
            context.Response.Close();
        }
    }

    private async Task RespondAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var path = request.Url!.AbsolutePath;
        var query = HttpUtility.ParseQueryString(request.Url.Query);
        if (path == _prefix + "/handshake")
        {
            await WriteAsync(context.Response, 200, "text/plain", "ok").ConfigureAwait(false);
            return;
        }

        if (path == _prefix + "/ack" && query["nonce"] is { Length: > 0 } acknowledged)
        {
            _acknowledged[acknowledged] = true;
            context.Response.StatusCode = 204;
            return;
        }

        if (path == _prefix + "/acked" && query["nonce"] is { Length: > 0 } asked)
        {
            await WriteAsync(context.Response, 200, "text/plain", _acknowledged.ContainsKey(asked) ? "1" : "0").ConfigureAwait(false);
            return;
        }

        if (!path.StartsWith(_prefix + "/", StringComparison.Ordinal)
            || !Uri.TryCreate(query["url"], UriKind.Absolute, out var url)
            || url.Scheme is not ("http" or "https"))
        {
            context.Response.StatusCode = 404;
            return;
        }

        switch (path[(_prefix.Length + 1)..])
        {
            case "admit":
                var cooldown = await NavigationGate.AdmitAsync(_limiter, url, _stop.Token).ConfigureAwait(false);
                await WriteAsync(context.Response, 200, "application/json", cooldown is { } wait
                    ? $$"""{"retryAfter":{{NavigationGate.RetrySeconds(wait).ToString(CultureInfo.InvariantCulture)}}}"""
                    : """{"retryAfter":null}""").ConfigureAwait(false);
                break;
            case "response" when request.HttpMethod == "POST" && int.TryParse(query["status"], CultureInfo.InvariantCulture, out var status):
                NavigationGate.Record(_limiter, url, status, query["retryAfter"]);
                context.Response.StatusCode = 204;
                break;
            case "limited" when int.TryParse(query["retry"], CultureInfo.InvariantCulture, out var retry):
                context.Response.Headers["Retry-After"] = retry.ToString(CultureInfo.InvariantCulture);
                await WriteAsync(context.Response, 429, "text/html; charset=utf-8", Encoding.UTF8.GetString(NavigationGate.RateLimitedPage(url, TimeSpan.FromSeconds(retry)))).ConfigureAwait(false);
                break;
            default:
                context.Response.StatusCode = 404;
                break;
        }
    }

    private static async Task WriteAsync(HttpListenerResponse response, int status, string contentType, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        response.StatusCode = status;
        response.ContentType = contentType;
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
    }
}
