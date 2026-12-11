using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sanare.Core.Throttling;

namespace Sanare.Core.Browser;

/// <summary>
/// A loopback CDP proxy in front of <c>lightpanda serve</c> that paces the navigations of out-of-process clients such as
/// agent-browser through a <see cref="HostRateLimiter"/>.
/// </summary>
/// <remarks>
/// <para>
/// Lightpanda keeps each page on the CDP connection that opened it, and refuses browser-level <c>Fetch.enable</c>, so
/// <see cref="BrowserThrottle"/> cannot intercept from a second connection. The proxy sits on the page-owning connection
/// instead: each client connection gets its own upstream connection, every attached page session is given a document-level
/// <c>Fetch.enable</c> as it appears, and the document requests it pauses are held until their host's turn, answered
/// locally with a 429 while the host is paused, and reported to the limiter, exactly as <see cref="BrowserThrottle"/> does.
/// Those document pauses are consumed by the proxy and never reach the client; every other message passes through untouched.
/// </para>
/// <para>
/// A client's own <c>Fetch.enable</c> is kept, with the proxy's patterns added, and its <c>Fetch.disable</c> only
/// removes the client's patterns. A client therefore cannot intercept document requests through the proxy.
/// </para>
/// </remarks>
internal sealed class LightpandaProxy : IAsyncDisposable
{
    // Ids of the proxy's own commands: a client's ids are small counters, and a reply in this range is swallowed.
    private const long InjectedIdBase = 1_000_000_000;

    private const int MaxMessageBytes = 64 * 1024 * 1024;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    private readonly HttpListener _listener = new();
    private readonly Uri _upstream;
    private readonly HostRateLimiter _limiter;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<Task, byte> _connections = new();
    private readonly Task _loop;

    private LightpandaProxy(Uri upstream, HostRateLimiter limiter, int port)
    {
        _upstream = upstream;
        _limiter = limiter;
        Endpoint = DevTools.Endpoint(port);
        try
        {
            _listener.Prefixes.Add($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/");
            _listener.Start();
        }
        catch
        {
            _listener.Close();
            _stop.Dispose();
            throw;
        }

        _loop = AcceptLoopAsync();
    }

    /// <summary>Gets the endpoint a client attaches to instead of Lightpanda's own.</summary>
    public Uri Endpoint { get; }

    /// <summary>Starts a proxy on a free loopback port in front of the DevTools endpoint at <paramref name="upstream"/>.</summary>
    public static LightpandaProxy Start(Uri upstream, HostRateLimiter limiter)
    {
        ArgumentNullException.ThrowIfNull(upstream);
        ArgumentNullException.ThrowIfNull(limiter);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new LightpandaProxy(upstream, limiter, DevTools.FreeLoopbackPort());
            }
            catch (HttpListenerException) when (attempt < 3)
            {
                // Another process took the port between choosing it and listening on it.
            }
        }
    }

    /// <summary>Stops listening and closes every connection; navigations held at that moment are let through.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested)
        {
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Close();
        await _loop.ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_connections.Keys).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Teardown must not throw because one connection faulted.
        }

        _stop.Dispose();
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

            var handling = context.Request.IsWebSocketRequest ? ProxySocketAsync(context) : ProxyHttpAsync(context);
            _connections[handling] = 0;
            _ = handling.ContinueWith(
                done =>
                {
                    _connections.TryRemove(done, out _);
                    _ = done.Exception;
                },
                TaskScheduler.Default);
        }
    }

    private async Task ProxyHttpAsync(HttpListenerContext context)
    {
        try
        {
            var target = context.Request.Url!;
            if (!string.Equals(context.Request.HttpMethod, "GET", StringComparison.Ordinal)
                || !target.AbsolutePath.StartsWith("/json", StringComparison.Ordinal))
            {
                TryRespond(context, 404);
                return;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"{_upstream.GetLeftPart(UriPartial.Authority)}{target.PathAndQuery}"));
            using var response = await Http.SendAsync(request, _stop.Token).ConfigureAwait(false);
            var body = (await response.Content.ReadAsStringAsync(_stop.Token).ConfigureAwait(false))
                .Replace(_upstream.Authority, Endpoint.Authority, StringComparison.Ordinal);
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Response.StatusCode = (int)response.StatusCode;
            context.Response.ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/json";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes, _stop.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or HttpListenerException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            TryRespond(context, 502);
        }
        finally
        {
            context.Response.Close();
        }
    }

    private async Task ProxySocketAsync(HttpListenerContext context)
    {
        using var upstream = new ClientWebSocket();
        try
        {
            await upstream.ConnectAsync(new Uri($"ws://{_upstream.Authority}{context.Request.Url!.PathAndQuery}"), _stop.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or HttpRequestException)
        {
            TryRespond(context, 502);
            context.Response.Close();
            return;
        }

        WebSocket client;
        try
        {
            client = (await context.AcceptWebSocketAsync(null).ConfigureAwait(false)).WebSocket;
        }
        catch (Exception exception) when (exception is WebSocketException or HttpListenerException or InvalidOperationException or ObjectDisposedException)
        {
            return;
        }

        using (client)
        {
            await new Connection(this, client, upstream).RunAsync().ConfigureAwait(false);
        }
    }

    private static void TryRespond(HttpListenerContext context, int status)
    {
        try
        {
            context.Response.StatusCode = status;
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException or HttpListenerException)
        {
        }
    }

    private static async Task<(WebSocketMessageType Type, ReadOnlyMemory<byte> Data)?> ReceiveAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var message = new ArrayBufferWriter<byte>();
        while (true)
        {
            var result = await socket.ReceiveAsync(message.GetMemory(16 * 1024), cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            message.Advance(result.Count);
            if (message.WrittenCount > MaxMessageBytes)
            {
                throw new WebSocketException(WebSocketError.Faulted, "A CDP message exceeded the proxy size limit.");
            }

            if (result.EndOfMessage)
            {
                return (result.MessageType, message.WrittenMemory);
            }
        }
    }

    private sealed class Connection(LightpandaProxy proxy, WebSocket client, ClientWebSocket upstream)
    {
        private readonly CancellationTokenSource _done = CancellationTokenSource.CreateLinkedTokenSource(proxy._stop.Token);
        private readonly SemaphoreSlim _toClient = new(1, 1);
        private readonly SemaphoreSlim _toUpstream = new(1, 1);
        private readonly ConcurrentDictionary<long, byte> _pending = new();
        private readonly ConcurrentDictionary<Task, byte> _handlers = new();
        private long _nextId = InjectedIdBase;

        public async Task RunAsync()
        {
            var fromClient = FromClientAsync();
            var fromUpstream = FromUpstreamAsync();
            try
            {
                var finished = await Task.WhenAny(fromClient, fromUpstream).ConfigureAwait(false);
                await _done.CancelAsync().ConfigureAwait(false);
                await finished.ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException)
            {
            }
            finally
            {
                await CloseAsync(client).ConfigureAwait(false);
                await CloseAsync(upstream).ConfigureAwait(false);
                await SettleAsync(fromClient, fromUpstream).ConfigureAwait(false);
                _done.Dispose();
                _toClient.Dispose();
                _toUpstream.Dispose();
            }
        }

        // Lets the pump that lost the race end before the token source and gates it uses are disposed, and observes its fault.
        private async Task SettleAsync(Task fromClient, Task fromUpstream)
        {
            await _done.CancelAsync().ConfigureAwait(false);
            try
            {
                await Task.WhenAll(fromClient, fromUpstream).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
            }

            try
            {
                await Task.WhenAll(_handlers.Keys).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
            }
        }

        private static async Task CloseAsync(WebSocket socket)
        {
            if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
            {
                return;
            }

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException)
            {
            }
        }

        private async Task FromClientAsync()
        {
            while (await ReceiveAsync(client, _done.Token).ConfigureAwait(false) is { } message)
            {
                var data = message.Data;
                if (message.Type == WebSocketMessageType.Text && Rewrite(data) is { } rewritten)
                {
                    data = rewritten;
                }

                await SendAsync(upstream, _toUpstream, message.Type, data, _done.Token).ConfigureAwait(false);
            }
        }

        private async Task FromUpstreamAsync()
        {
            while (await ReceiveAsync(upstream, _done.Token).ConfigureAwait(false) is { } message)
            {
                if (message.Type == WebSocketMessageType.Text && await InspectAsync(message.Data).ConfigureAwait(false))
                {
                    continue;
                }

                await SendAsync(client, _toClient, message.Type, message.Data, _done.Token).ConfigureAwait(false);
            }
        }

        // Returns whether the proxy consumed the message, so it is not passed to the client.
        private async Task<bool> InspectAsync(ReadOnlyMemory<byte> data)
        {
            var paused = data.Span.IndexOf("\"Fetch.requestPaused\""u8) >= 0;
            var attached = data.Span.IndexOf("\"Target.attachedToTarget\""u8) >= 0;
            if (!paused && !attached && _pending.IsEmpty)
            {
                return false;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(data);
            }
            catch (JsonException)
            {
                return false;
            }

            using (document)
            {
                var root = document.RootElement;
                if (root.TryGetProperty("id", out var id) && id.TryGetInt64(out var replied) && _pending.TryRemove(replied, out _))
                {
                    return true;
                }

                var method = root.TryGetProperty("method", out var name) ? name.GetString() : null;
                var sessionId = root.TryGetProperty("sessionId", out var session) ? session.GetString() : null;
                if (method == "Fetch.requestPaused" && root.TryGetProperty("params", out var parameters)
                    && parameters.TryGetProperty("resourceType", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "Document"
                    && parameters.TryGetProperty("requestId", out var pausedId) && pausedId.ValueKind == JsonValueKind.String && pausedId.GetString() is { } requestId)
                {
                    // The element is owned by the document, which is disposed here, so the handler works on its own copy.
                    var handling = HandlePausedAsync(requestId, sessionId, parameters.Clone());
                    _handlers[handling] = 0;
                    _ = handling.ContinueWith(
                        done =>
                        {
                            _handlers.TryRemove(done, out _);
                            _ = done.Exception;
                        },
                        TaskScheduler.Default);
                    return true;
                }

                if (method == "Target.attachedToTarget" && sessionId is null
                    && root.TryGetProperty("params", out var attachment)
                    && attachment.TryGetProperty("sessionId", out var attachedSession) && attachedSession.GetString() is { } pageSession
                    && attachment.TryGetProperty("targetInfo", out var info) && info.TryGetProperty("type", out var targetType) && targetType.GetString() == "page")
                {
                    // Sent before the event is forwarded, so the page is intercepted before the client can navigate it.
                    await InjectAsync("Fetch.enable", new JsonObject { ["patterns"] = DocumentPatterns() }, pageSession).ConfigureAwait(false);
                }
            }

            return false;
        }

        private async Task HandlePausedAsync(string requestId, string? sessionId, JsonElement paused)
        {
            try
            {
                try
                {
                    if (await NavigationGate.ResolvePausedAsync(proxy._limiter, paused, _done.Token).ConfigureAwait(false) is { } refusal)
                    {
                        await InjectAsync("Fetch.fulfillRequest", RateLimited(requestId, refusal), sessionId).ConfigureAwait(false);
                        return;
                    }
                }
                catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
                {
                    // A paused request must always be released, or the page hangs until its navigation times out.
                }

                await InjectAsync("Fetch.continueRequest", new JsonObject { ["requestId"] = requestId }, sessionId).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException or InvalidOperationException)
            {
                // The connection closed while the request was held; the page is gone with it.
            }
        }

        private static JsonObject RateLimited(string requestId, NavigationGate.Refusal refusal) => new()
        {
            ["requestId"] = requestId,
            ["responseCode"] = 429,
            ["responseHeaders"] = new JsonArray
            {
                new JsonObject { ["name"] = "Content-Type", ["value"] = "text/html; charset=utf-8" },
                new JsonObject { ["name"] = "Retry-After", ["value"] = NavigationGate.RetrySeconds(refusal.Cooldown).ToString(CultureInfo.InvariantCulture) },
                new JsonObject { ["name"] = NavigationGate.LocalHeader, ["value"] = "1" },
            },
            ["body"] = Convert.ToBase64String(NavigationGate.RateLimitedPage(refusal.Url, refusal.Cooldown)),
        };

        private async Task InjectAsync(string method, JsonObject parameters, string? sessionId)
        {
            var id = Interlocked.Increment(ref _nextId);
            _pending[id] = 0;
            var command = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters };
            if (sessionId is not null)
            {
                command["sessionId"] = sessionId;
            }

            await SendAsync(upstream, _toUpstream, WebSocketMessageType.Text, Encoding.UTF8.GetBytes(command.ToJsonString()), _done.Token).ConfigureAwait(false);
        }

        // Keeps a client's own interception working next to the proxy's, and stops its Fetch.disable from removing the proxy's.
        private static byte[]? Rewrite(ReadOnlyMemory<byte> data)
        {
            if (data.Span.IndexOf("\"Fetch.enable\""u8) < 0 && data.Span.IndexOf("\"Fetch.disable\""u8) < 0)
            {
                return null;
            }

            try
            {
                if (JsonNode.Parse(data.Span) is not JsonObject command)
                {
                    return null;
                }

                var parameters = command["params"] as JsonObject ?? [];
                switch (command["method"]?.GetValue<string>())
                {
                    case "Fetch.enable":
                        var patterns = DocumentPatterns();
                        var client = parameters["patterns"] as JsonArray ?? [new JsonObject { ["urlPattern"] = "*" }];
                        foreach (var pattern in client.ToArray())
                        {
                            client.Remove(pattern);
                            patterns.Add(pattern);
                        }

                        parameters["patterns"] = patterns;
                        break;
                    case "Fetch.disable":
                        command["method"] = "Fetch.enable";
                        parameters = new JsonObject { ["patterns"] = DocumentPatterns() };
                        break;
                    default:
                        return null;
                }

                command["params"] = parameters;
                return Encoding.UTF8.GetBytes(command.ToJsonString());
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
            {
                return null;
            }
        }

        private static JsonArray DocumentPatterns() =>
        [
            new JsonObject { ["urlPattern"] = "*", ["resourceType"] = "Document", ["requestStage"] = "Request" },
            new JsonObject { ["urlPattern"] = "*", ["resourceType"] = "Document", ["requestStage"] = "Response" },
        ];

        private static async Task SendAsync(WebSocket socket, SemaphoreSlim gate, WebSocketMessageType type, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await socket.SendAsync(data, type, endOfMessage: true, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
    }
}
