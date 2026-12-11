using System.Collections.Concurrent;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sanare.Core.Throttling;

namespace Sanare.Core.Browser;

/// <summary>
/// One client's CDP WebSocket relayed to Lightpanda, with that client's page navigations paced by a <see cref="HostRateLimiter"/>.
/// </summary>
/// <remarks>
/// <para>
/// Lightpanda sends <c>Fetch.requestPaused</c> only to the session that enabled <c>Fetch</c> on a page. The connection therefore
/// enables it itself, for document requests, on the first session the client attaches to each page (the
/// <c>Target.attachedToTarget</c> event it relays), holds each request until its host's turn, answers a host that is backing off
/// with a local 429 page, and reports every document response to the limiter, as <see cref="BrowserThrottle"/> does for Chromium.
/// These events never reach the client.
/// </para>
/// <para>
/// Pacing owns <c>Fetch</c> on the connection: a client's <c>Fetch.enable</c> and <c>Fetch.disable</c> are acknowledged without
/// being forwarded, so it cannot switch pacing off or take the events, and its other <c>Fetch</c> commands fail.
/// </para>
/// </remarks>
internal sealed class PacedCdpConnection(WebSocket client, WebSocket upstream, HostRateLimiter limiter)
{
    // Commands this class sends carry ids from here up, far above the sequential ids clients use, and their replies are not relayed.
    private const long FirstOwnId = 1_000_000_000;
    private const int InspectUnmarkedUpTo = 64 * 1024;

    private static readonly byte[][] Markers =
    [
        "Fetch.requestPaused"u8.ToArray(),
        "Target.attachedToTarget"u8.ToArray(),
        "Target.detachedFromTarget"u8.ToArray(),
    ];

    private static readonly byte[] FetchCommand = "\"Fetch."u8.ToArray();
    private static readonly JsonDocumentOptions DeepDocument = new() { MaxDepth = 4096 };

    private readonly SemaphoreSlim _clientSend = new(1, 1);
    private readonly SemaphoreSlim _upstreamSend = new(1, 1);
    private readonly ConcurrentDictionary<string, string> _pacedTargets = new();
    private readonly ConcurrentDictionary<string, string> _pageSessions = new();
    private readonly ConcurrentDictionary<Task, byte> _held = new();
    private long _nextId = FirstOwnId;

    /// <summary>Relays messages until either side closes; navigations still held are released.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pumps = new[]
        {
            PumpAsync(client, upstream, fromClient: true, stop.Token),
            PumpAsync(upstream, client, fromClient: false, stop.Token),
        };
        try
        {
            await Task.WhenAny(pumps).ConfigureAwait(false);
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(pumps).ConfigureAwait(false);
            await Task.WhenAll(_held.Keys).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
        finally
        {
            client.Abort();
            upstream.Abort();
        }
    }

    private async Task PumpAsync(WebSocket from, WebSocket to, bool fromClient, CancellationToken cancellationToken)
    {
        try
        {
            while (await ReceiveAsync(from, cancellationToken).ConfigureAwait(false) is { } message)
            {
                var forward = fromClient
                    ? await InspectFromClientAsync(message, cancellationToken).ConfigureAwait(false)
                    : await InspectFromUpstreamAsync(message, cancellationToken).ConfigureAwait(false);
                if (forward)
                {
                    await SendAsync(to, message, cancellationToken).ConfigureAwait(false);
                }
            }

            await CloseAsync(to).ConfigureAwait(false);
            await CloseAsync(from).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or IOException or JsonException or KeyNotFoundException)
        {
        }
    }

    private async Task<bool> InspectFromClientAsync(byte[] message, CancellationToken cancellationToken)
    {
        if (message.AsSpan().IndexOf(FetchCommand) < 0 || Classify(message) is not ({ } name, _) || !name.StartsWith("Fetch.", StringComparison.Ordinal))
        {
            return true;
        }

        using var document = JsonDocument.Parse(message, DeepDocument);
        var root = document.RootElement;
        if (!root.TryGetProperty("id", out var id))
        {
            return true;
        }

        var reply = new JsonObject { ["id"] = JsonNode.Parse(id.GetRawText()) };
        if (name is "Fetch.enable" or "Fetch.disable")
        {
            reply["result"] = new JsonObject();
        }
        else
        {
            reply["error"] = new JsonObject
            {
                ["code"] = -32601,
                ["message"] = $"'{name}' is not available: Sanare's navigation pacing owns Fetch on this connection.",
            };
        }

        if (root.TryGetProperty("sessionId", out var session) && session.GetString() is { } sessionId)
        {
            reply["sessionId"] = sessionId;
        }

        await SendAsync(client, Encoding.UTF8.GetBytes(reply.ToJsonString()), cancellationToken, _clientSend).ConfigureAwait(false);
        return false;
    }

    private async Task<bool> InspectFromUpstreamAsync(byte[] message, CancellationToken cancellationToken)
    {
        // Replies to this class's own commands are short and carry no marker, so only a long unmarked message (a page's DOM or a body) skips parsing.
        if (message.Length > InspectUnmarkedUpTo && !Markers.Any(marker => message.AsSpan().IndexOf(marker) >= 0))
        {
            return true;
        }

        var (method, id) = Classify(message);
        if (id >= FirstOwnId)
        {
            return false;
        }

        switch (method)
        {
            case "Fetch.requestPaused":
                var holding = HandlePausedAsync(JsonDocument.Parse(message, DeepDocument), cancellationToken);
                _held[holding] = 0;
                _ = holding.ContinueWith(done =>
        {
            _held.TryRemove(done, out _);
            _ = done.Exception;
        }, TaskScheduler.Default);
                return false;
            case "Target.attachedToTarget":
                using (var attached = JsonDocument.Parse(message, DeepDocument))
                {
                    await PaceNewTargetAsync(attached.RootElement, cancellationToken).ConfigureAwait(false);
                }

                return true;
            case "Target.detachedFromTarget":
                using (var detached = JsonDocument.Parse(message, DeepDocument))
                {
                    await ForgetSessionAsync(detached.RootElement, cancellationToken).ConfigureAwait(false);
                }

                return true;
            default:
                return true;
        }
    }

    // Reads only the top-level id and method, skipping everything else, so a reply nested deeper than JsonDocument allows still relays.
    private static (string? Method, long? Id) Classify(byte[] message)
    {
        string? method = null;
        long? id = null;
        try
        {
            var reader = new Utf8JsonReader(message, new JsonReaderOptions { MaxDepth = 4096 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return (null, null);
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.GetString();
                reader.Read();
                if (name == "method" && reader.TokenType == JsonTokenType.String)
                {
                    method = reader.GetString();
                }
                else if (name == "id" && reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var number))
                {
                    id = number;
                }
                else
                {
                    reader.Skip();
                }
            }
        }
        catch (JsonException)
        {
        }

        return (method, id);
    }

    private async Task PaceNewTargetAsync(JsonElement root, CancellationToken cancellationToken)
    {
        if (!root.TryGetProperty("params", out var parameters)
            || parameters.GetProperty("sessionId").GetString() is not { } sessionId
            || sessionId == "STARTUP"
            || !parameters.TryGetProperty("targetInfo", out var info)
            || info.GetProperty("type").GetString() != "page"
            || info.GetProperty("targetId").GetString() is not { } targetId)
        {
            return;
        }

        _pageSessions[sessionId] = targetId;
        if (!_pacedTargets.TryAdd(targetId, sessionId))
        {
            return;
        }

        // Sent before the event reaches the client, so no command of the client can navigate the page unpaced.
        await EnableFetchAsync(sessionId, cancellationToken).ConfigureAwait(false);
    }

    private Task EnableFetchAsync(string sessionId, CancellationToken cancellationToken) =>
        SendCommandAsync("Fetch.enable", sessionId, new JsonObject
        {
            ["patterns"] = new JsonArray(
                new JsonObject { ["urlPattern"] = "*", ["resourceType"] = "Document", ["requestStage"] = "Request" },
                new JsonObject { ["urlPattern"] = "*", ["resourceType"] = "Document", ["requestStage"] = "Response" }),
        }, cancellationToken);

    // Detaching the session that enabled Fetch ends interception for the page, so a session still attached to it takes over.
    private async Task ForgetSessionAsync(JsonElement root, CancellationToken cancellationToken)
    {
        if (!root.TryGetProperty("params", out var parameters) || !parameters.TryGetProperty("sessionId", out var session) || session.GetString() is not { } sessionId)
        {
            return;
        }

        _pageSessions.TryRemove(sessionId, out _);
        foreach (var (targetId, owner) in _pacedTargets)
        {
            if (owner != sessionId)
            {
                continue;
            }

            _pacedTargets.TryRemove(targetId, out _);
            var survivor = _pageSessions.FirstOrDefault(page => page.Value == targetId).Key;
            if (survivor is not null && _pacedTargets.TryAdd(targetId, survivor))
            {
                await EnableFetchAsync(survivor, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task HandlePausedAsync(JsonDocument document, CancellationToken cancellationToken)
    {
        using (document)
        {
            var root = document.RootElement;
            var sessionId = root.TryGetProperty("sessionId", out var session) ? session.GetString() : null;
            string? requestId = null;
            try
            {
                var paused = root.GetProperty("params");
                requestId = paused.GetProperty("requestId").GetString();
                if (requestId is null)
                {
                    return;
                }

                await DecideAsync(requestId, sessionId, paused, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // A paused request must always be released, or the page hangs until its navigation times out.
                if (requestId is not null)
                {
                    await SendCommandAsync("Fetch.continueRequest", sessionId, new JsonObject { ["requestId"] = requestId }, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task DecideAsync(string requestId, string? sessionId, JsonElement paused, CancellationToken cancellationToken)
    {
        var continueRequest = new JsonObject { ["requestId"] = requestId };
        if (!Uri.TryCreate(paused.GetProperty("request").GetProperty("url").GetString(), UriKind.Absolute, out var url)
            || url.Scheme is not ("http" or "https"))
        {
            await SendCommandAsync("Fetch.continueRequest", sessionId, continueRequest, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (paused.TryGetProperty("responseStatusCode", out var status))
        {
            var retryAfter = paused.TryGetProperty("responseHeaders", out var headers) ? BrowserThrottle.Header(headers, "Retry-After") : null;
            NavigationGate.Record(limiter, url, status.GetInt32(), retryAfter);
            await SendCommandAsync("Fetch.continueRequest", sessionId, continueRequest, cancellationToken).ConfigureAwait(false);
            return;
        }

        // A failed load has no status to record and must not claim another turn.
        if (paused.TryGetProperty("responseErrorReason", out _))
        {
            await SendCommandAsync("Fetch.continueRequest", sessionId, continueRequest, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (await NavigationGate.AdmitAsync(limiter, url, cancellationToken).ConfigureAwait(false) is not { } cooldown)
        {
            await SendCommandAsync("Fetch.continueRequest", sessionId, continueRequest, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        await SendCommandAsync("Fetch.fulfillRequest", sessionId, new JsonObject
        {
            ["requestId"] = requestId,
            ["responseCode"] = 429,
            ["responseHeaders"] = new JsonArray(
                new JsonObject { ["name"] = "Content-Type", ["value"] = "text/html; charset=utf-8" },
                new JsonObject { ["name"] = "Retry-After", ["value"] = NavigationGate.RetrySeconds(cooldown).ToString(CultureInfo.InvariantCulture) }),
            ["body"] = Convert.ToBase64String(NavigationGate.RateLimitedPage(url, cooldown)),
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task SendCommandAsync(string method, string? sessionId, JsonObject parameters, CancellationToken cancellationToken)
    {
        var command = new JsonObject { ["id"] = Interlocked.Increment(ref _nextId), ["method"] = method, ["params"] = parameters };
        if (sessionId is not null)
        {
            command["sessionId"] = sessionId;
        }

        try
        {
            await SendAsync(upstream, Encoding.UTF8.GetBytes(command.ToJsonString()), cancellationToken, _upstreamSend).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or IOException)
        {
            // The page or the connection closed while the request was held; Lightpanda releases what it paused.
        }
    }

    private Task SendAsync(WebSocket to, byte[] message, CancellationToken cancellationToken) =>
        SendAsync(to, message, cancellationToken, ReferenceEquals(to, client) ? _clientSend : _upstreamSend);

    private static async Task SendAsync(WebSocket to, byte[] message, CancellationToken cancellationToken, SemaphoreSlim gate)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await to.SendAsync(message, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<byte[]?> ReceiveAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            message.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        return message.ToArray();
    }

    private static async Task CloseAsync(WebSocket socket)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }
}
