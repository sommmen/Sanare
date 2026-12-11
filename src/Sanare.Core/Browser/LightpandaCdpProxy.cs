using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using Sanare.Core.Throttling;

namespace Sanare.Core.Browser;

/// <summary>
/// A loopback DevTools endpoint in front of <c>lightpanda serve</c> that applies a <see cref="HostRateLimiter"/> to the page
/// navigations of every client attached through it, such as agent-browser.
/// </summary>
/// <remarks>
/// Lightpanda keeps each page on the CDP connection that opened it and sends <c>Fetch.requestPaused</c> only to the session that
/// enabled <c>Fetch</c>, so <see cref="BrowserThrottle"/> cannot intercept from a second connection. The proxy therefore owns the
/// interception on the client's own connection: see <see cref="PacedCdpConnection"/>. HTTP requests (<c>/json/version</c> and
/// friends) are forwarded with the browser's address rewritten to the proxy's.
/// </remarks>
internal sealed class LightpandaCdpProxy : IAsyncDisposable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    private readonly HttpListener _listener = new();
    private readonly int _upstreamPort;
    private readonly HostRateLimiter _limiter;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<Task, byte> _connections = new();
    private readonly Task _loop;

    private LightpandaCdpProxy(int upstreamPort, int port, HostRateLimiter limiter)
    {
        _upstreamPort = upstreamPort;
        _limiter = limiter;
        Port = port;
        _listener.Prefixes.Add($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/");
        _listener.Start();
        _loop = AcceptLoopAsync();
    }

    /// <summary>Gets the loopback port clients attach to.</summary>
    public int Port { get; }

    /// <summary>Starts a proxy for the DevTools endpoint on <paramref name="upstreamPort"/>.</summary>
    public static LightpandaCdpProxy Start(int upstreamPort, HostRateLimiter limiter) =>
        new(upstreamPort, DevTools.FreeLoopbackPort(), limiter);

    public async ValueTask DisposeAsync()
    {
        // Cancelling releases navigations held for their host's turn, so closing never waits on a pacing queue.
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Close();
        await _loop.ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_connections.Keys).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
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
                if (_stop.IsCancellationRequested || !_listener.IsListening)
                {
                    return;
                }

                continue;
            }

            var handling = HandleAsync(context);
            _connections[handling] = 0;
            _ = handling.ContinueWith(done => _connections.TryRemove(done, out _), TaskScheduler.Default);
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        try
        {
            if (context.Request.IsWebSocketRequest)
            {
                await ProxyWebSocketAsync(context).ConfigureAwait(false);
                return;
            }

            await ProxyHttpAsync(context).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpListenerException or WebSocketException or HttpRequestException or ObjectDisposedException or InvalidOperationException or OperationCanceledException or IOException)
        {
        }
    }

    private async Task ProxyHttpAsync(HttpListenerContext context)
    {
        var response = context.Response;
        try
        {
            using var upstream = await Http.GetAsync(new Uri($"http://127.0.0.1:{_upstreamPort.ToString(CultureInfo.InvariantCulture)}{context.Request.RawUrl}"), _stop.Token).ConfigureAwait(false);
            var body = await upstream.Content.ReadAsStringAsync(_stop.Token).ConfigureAwait(false);
            var proxied = Encoding.UTF8.GetBytes(body
                .Replace($"127.0.0.1:{_upstreamPort.ToString(CultureInfo.InvariantCulture)}", $"127.0.0.1:{Port.ToString(CultureInfo.InvariantCulture)}", StringComparison.Ordinal)
                .Replace($"localhost:{_upstreamPort.ToString(CultureInfo.InvariantCulture)}", $"127.0.0.1:{Port.ToString(CultureInfo.InvariantCulture)}", StringComparison.Ordinal));
            response.StatusCode = (int)upstream.StatusCode;
            response.ContentType = upstream.Content.Headers.ContentType?.ToString() ?? "application/json";
            response.ContentLength64 = proxied.Length;
            await response.OutputStream.WriteAsync(proxied, _stop.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            response.StatusCode = 502;
        }
        finally
        {
            response.Close();
        }
    }

    private async Task ProxyWebSocketAsync(HttpListenerContext context)
    {
        var upstream = new ClientWebSocket();
        try
        {
            await upstream.ConnectAsync(
                new Uri($"ws://127.0.0.1:{_upstreamPort.ToString(CultureInfo.InvariantCulture)}{context.Request.Url!.PathAndQuery}"),
                _stop.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or HttpRequestException)
        {
            upstream.Dispose();
            context.Response.StatusCode = 502;
            context.Response.Close();
            return;
        }

        using (upstream)
        {
            var accepted = await context.AcceptWebSocketAsync(subProtocol: null).ConfigureAwait(false);
            using var client = accepted.WebSocket;
            await new PacedCdpConnection(client, upstream, _limiter).RunAsync(_stop.Token).ConfigureAwait(false);
        }
    }
}
