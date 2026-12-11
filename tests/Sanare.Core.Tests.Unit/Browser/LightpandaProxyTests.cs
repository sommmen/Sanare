using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Sanare.Core.Browser;
using Sanare.Core.Throttling;

namespace Sanare.Core.Tests.Unit.Browser;

public sealed class LightpandaProxyTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private static readonly RateLimitOptions Paced = new()
    {
        MinDelay = TimeSpan.FromMilliseconds(400),
        Jitter = TimeSpan.Zero,
        BackoffBase = TimeSpan.FromSeconds(30),
        MaxBackoff = TimeSpan.FromMinutes(1),
        MaxHold = TimeSpan.FromSeconds(2),
    };

    [Fact]
    public async Task Http_RewritesTheUpstreamAddressInTheVersionDocument()
    {
        await using var upstream = FakeCdpServer.Start();
        await using var proxy = LightpandaProxy.Start(upstream.Endpoint, new HostRateLimiter());

        var version = await new HttpClient().GetStringAsync(new Uri(proxy.Endpoint, "json/version"), TestContext.Current.CancellationToken);

        Assert.Contains($"ws://{proxy.Endpoint.Authority}/", version, StringComparison.Ordinal);
        Assert.DoesNotContain(upstream.Endpoint.Authority, version, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AttachedPage_GetsADocumentFetchEnableBeforeTheClientHearsOfIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var upstream = FakeCdpServer.Start();
        await using var proxy = LightpandaProxy.Start(upstream.Endpoint, new HostRateLimiter());
        using var client = await ConnectAsync(proxy, ct);

        await upstream.SendAsync(AttachedToTarget("SID-1", "page"), ct);
        var enable = await upstream.ReceiveAsync(ct);
        var forwarded = await ReceiveAsync(client, ct);

        Assert.Equal("Fetch.enable", enable["method"]!.GetValue<string>());
        Assert.Equal("SID-1", enable["sessionId"]!.GetValue<string>());
        var patterns = enable["params"]!["patterns"]!.AsArray();
        Assert.Equal(["Request", "Response"], patterns.Select(pattern => pattern!["requestStage"]!.GetValue<string>()));
        Assert.All(patterns, pattern => Assert.Equal("Document", pattern!["resourceType"]!.GetValue<string>()));
        Assert.Equal("Target.attachedToTarget", forwarded["method"]!.GetValue<string>());
    }

    [Fact]
    public async Task AttachedNonPageTarget_IsNotIntercepted()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var upstream = FakeCdpServer.Start();
        await using var proxy = LightpandaProxy.Start(upstream.Endpoint, new HostRateLimiter());
        using var client = await ConnectAsync(proxy, ct);

        await upstream.SendAsync(AttachedToTarget("SID-1", "browser"), ct);
        await ReceiveAsync(client, ct);
        await SendAsync(client, new JsonObject { ["id"] = 1, ["method"] = "Browser.getVersion", ["params"] = new JsonObject() }, ct);

        Assert.Equal("Browser.getVersion", (await upstream.ReceiveAsync(ct))["method"]!.GetValue<string>());
    }

    [Fact]
    public async Task DocumentRequests_AreHeldUntilTheirHostsTurnAndNeverReachTheClient()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var upstream = FakeCdpServer.Start();
        await using var proxy = LightpandaProxy.Start(upstream.Endpoint, new HostRateLimiter(Paced));
        using var client = await ConnectAsync(proxy, ct);
        await AttachAsync(upstream, ct);

        await upstream.SendAsync(RequestPaused("INT-1", "http://shop.test/a", "Document"), ct);
        var first = await upstream.ReceiveAsync(ct);
        var firstAt = DateTime.UtcNow;
        await upstream.SendAsync(RequestPaused("INT-2", "http://shop.test/b", "Document"), ct);
        var second = await upstream.ReceiveAsync(ct);
        var gap = DateTime.UtcNow - firstAt;
        await upstream.SendAsync(RequestPaused("INT-3", "http://other.test/", "Document"), ct);
        var otherHost = await upstream.ReceiveAsync(ct);
        await upstream.SendAsync(RequestPaused("INT-4", "http://shop.test/c", "Stylesheet"), ct);

        Assert.Equal(("Fetch.continueRequest", "INT-1", "SID-1"), Describe(first));
        Assert.Equal(("Fetch.continueRequest", "INT-2", "SID-1"), Describe(second));
        Assert.InRange(gap, Paced.MinDelay - TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(5));
        Assert.Equal("Fetch.continueRequest", Describe(otherHost).Method);
        Assert.Equal("Target.attachedToTarget", (await ReceiveAsync(client, ct))["method"]!.GetValue<string>());
        var delivered = await ReceiveAsync(client, ct);
        Assert.Equal("INT-4", delivered["params"]!["requestId"]!.GetValue<string>());
    }

    [Fact]
    public async Task ThrottleResponse_PausesTheHostAndLaterNavigationsAreAnsweredLocallyWith429()
    {
        var ct = TestContext.Current.CancellationToken;
        var limiter = new HostRateLimiter(Paced);
        await using var upstream = FakeCdpServer.Start();
        await using var proxy = LightpandaProxy.Start(upstream.Endpoint, limiter);
        using var client = await ConnectAsync(proxy, ct);
        await AttachAsync(upstream, ct);
        var url = new Uri("http://shop.test/a");

        await upstream.SendAsync(ResponsePaused("INT-1", url.ToString(), 429, retryAfter: "40"), ct);
        Assert.Equal("Fetch.continueRequest", Describe(await upstream.ReceiveAsync(ct)).Method);
        await upstream.SendAsync(RequestPaused("INT-2", "http://shop.test/b", "Document"), ct);
        var refused = await upstream.ReceiveAsync(ct);

        Assert.True(limiter.Cooldown(url) > TimeSpan.FromSeconds(30));
        Assert.Equal(1, limiter.GetStatistics(url).ThrottleResponses[429]);
        Assert.Equal(("Fetch.fulfillRequest", "INT-2", "SID-1"), Describe(refused));
        Assert.Equal(429, refused["params"]!["responseCode"]!.GetValue<int>());
        var headers = refused["params"]!["responseHeaders"]!.AsArray().ToDictionary(h => h!["name"]!.GetValue<string>(), h => h!["value"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase);
        Assert.InRange(int.Parse(headers["Retry-After"], System.Globalization.CultureInfo.InvariantCulture), 30, 40);
        Assert.Equal("1", headers["x-sanare-paced"]);
        Assert.Contains("429 Rate limited", Encoding.UTF8.GetString(Convert.FromBase64String(refused["params"]!["body"]!.GetValue<string>())), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LocallyAnswered429_IsNotReportedBackToTheLimiter()
    {
        var ct = TestContext.Current.CancellationToken;
        var limiter = new HostRateLimiter(Paced);
        await using var upstream = FakeCdpServer.Start();
        await using var proxy = LightpandaProxy.Start(upstream.Endpoint, limiter);
        using var client = await ConnectAsync(proxy, ct);
        await AttachAsync(upstream, ct);
        var url = new Uri("http://shop.test/a");
        limiter.RecordResponse(url, 429);

        await upstream.SendAsync(ResponsePaused("INT-1", url.ToString(), 429, local: true), ct);
        await upstream.ReceiveAsync(ct);

        Assert.Equal(1, limiter.GetStatistics(url).ThrottleResponses[429]);
    }

    [Fact]
    public async Task ClientFetchEnable_KeepsItsPatternsNextToTheDocumentOnes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var upstream = FakeCdpServer.Start();
        await using var proxy = LightpandaProxy.Start(upstream.Endpoint, new HostRateLimiter());
        using var client = await ConnectAsync(proxy, ct);

        await SendAsync(client, JsonNode.Parse("""{"id":7,"method":"Fetch.enable","sessionId":"SID-1","params":{"patterns":[{"urlPattern":"*.js","resourceType":"Script"}]}}""")!.AsObject(), ct);
        var forwarded = await upstream.ReceiveAsync(ct);

        var patterns = forwarded["params"]!["patterns"]!.AsArray();
        Assert.Equal(7, forwarded["id"]!.GetValue<int>());
        Assert.Equal(3, patterns.Count);
        Assert.Contains(patterns, pattern => pattern!["resourceType"]!.GetValue<string>() == "Script");
        Assert.Equal(2, patterns.Count(pattern => pattern!["resourceType"]!.GetValue<string>() == "Document"));
    }

    [Fact]
    public async Task ClientFetchDisable_KeepsTheDocumentInterceptionOn()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var upstream = FakeCdpServer.Start();
        await using var proxy = LightpandaProxy.Start(upstream.Endpoint, new HostRateLimiter());
        using var client = await ConnectAsync(proxy, ct);

        await SendAsync(client, JsonNode.Parse("""{"id":8,"method":"Fetch.disable","sessionId":"SID-1","params":{}}""")!.AsObject(), ct);
        var forwarded = await upstream.ReceiveAsync(ct);

        Assert.Equal("Fetch.enable", forwarded["method"]!.GetValue<string>());
        Assert.Equal(8, forwarded["id"]!.GetValue<int>());
        Assert.All(forwarded["params"]!["patterns"]!.AsArray(), pattern => Assert.Equal("Document", pattern!["resourceType"]!.GetValue<string>()));
    }

    [Fact]
    public async Task OtherMessages_PassThroughBothWaysUntouchedAndTheProxysOwnRepliesAreSwallowed()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var upstream = FakeCdpServer.Start();
        await using var proxy = LightpandaProxy.Start(upstream.Endpoint, new HostRateLimiter());
        using var client = await ConnectAsync(proxy, ct);

        await upstream.SendAsync(AttachedToTarget("SID-1", "page"), ct);
        var enable = await upstream.ReceiveAsync(ct);
        await upstream.SendAsync(new JsonObject { ["id"] = enable["id"]!.GetValue<long>(), ["result"] = new JsonObject(), ["sessionId"] = "SID-1" }, ct);
        await upstream.SendAsync(new JsonObject { ["method"] = "Page.loadEventFired", ["params"] = new JsonObject { ["timestamp"] = 1 }, ["sessionId"] = "SID-1" }, ct);
        await SendAsync(client, JsonNode.Parse("""{"id":3,"method":"Page.navigate","sessionId":"SID-1","params":{"url":"http://shop.test/"}}""")!.AsObject(), ct);

        Assert.Equal("Target.attachedToTarget", (await ReceiveAsync(client, ct))["method"]!.GetValue<string>());
        Assert.Equal("Page.loadEventFired", (await ReceiveAsync(client, ct))["method"]!.GetValue<string>());
        var navigate = await upstream.ReceiveAsync(ct);
        Assert.Equal("Page.navigate", navigate["method"]!.GetValue<string>());
        Assert.Equal("http://shop.test/", navigate["params"]!["url"]!.GetValue<string>());
    }

    [Fact]
    public async Task Dispose_ClosesAnOpenConnection()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var upstream = FakeCdpServer.Start();
        var proxy = LightpandaProxy.Start(upstream.Endpoint, new HostRateLimiter());
        using var client = await ConnectAsync(proxy, ct);

        await proxy.DisposeAsync();

        var buffer = new byte[16];
        var closed = false;
        try
        {
            closed = (await client.ReceiveAsync(buffer, ct)).MessageType == WebSocketMessageType.Close;
        }
        catch (WebSocketException)
        {
            closed = true;
        }

        Assert.True(closed);
    }

    private static (string Method, string RequestId, string? Session) Describe(JsonNode command) =>
        (command["method"]!.GetValue<string>(), command["params"]!["requestId"]!.GetValue<string>(), command["sessionId"]?.GetValue<string>());

    private static async Task AttachAsync(FakeCdpServer upstream, CancellationToken ct)
    {
        await upstream.SendAsync(AttachedToTarget("SID-1", "page"), ct);
        await upstream.ReceiveAsync(ct);
    }

    private static JsonObject AttachedToTarget(string sessionId, string type) => new()
    {
        ["method"] = "Target.attachedToTarget",
        ["params"] = new JsonObject
        {
            ["sessionId"] = sessionId,
            ["targetInfo"] = new JsonObject { ["targetId"] = "FID-1", ["type"] = type },
            ["waitingForDebugger"] = false,
        },
    };

    private static JsonObject RequestPaused(string requestId, string url, string resourceType) => new()
    {
        ["method"] = "Fetch.requestPaused",
        ["sessionId"] = "SID-1",
        ["params"] = new JsonObject
        {
            ["requestId"] = requestId,
            ["request"] = new JsonObject { ["url"] = url, ["method"] = "GET" },
            ["resourceType"] = resourceType,
        },
    };

    private static JsonObject ResponsePaused(string requestId, string url, int status, string? retryAfter = null, bool local = false)
    {
        var headers = new JsonArray();
        if (retryAfter is not null)
        {
            headers.Add(new JsonObject { ["name"] = "Retry-After", ["value"] = retryAfter });
        }

        if (local)
        {
            headers.Add(new JsonObject { ["name"] = "x-sanare-paced", ["value"] = "1" });
        }

        var paused = RequestPaused(requestId, url, "Document");
        paused["params"]!["responseStatusCode"] = status;
        paused["params"]!["responseHeaders"] = headers;
        return paused;
    }

    private static async Task<ClientWebSocket> ConnectAsync(LightpandaProxy proxy, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://{proxy.Endpoint.Authority}/"), ct);
        return socket;
    }

    private static Task SendAsync(ClientWebSocket socket, JsonObject message, CancellationToken ct) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, ct);

    private static async Task<JsonNode> ReceiveAsync(WebSocket socket, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Wait);
        var buffer = new byte[64 * 1024];
        var length = 0;
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(length), timeout.Token);
            length += result.Count;
            if (result.EndOfMessage)
            {
                return JsonNode.Parse(buffer.AsSpan(0, length))!;
            }
        }
    }

    // Stands in for lightpanda serve: it answers /json/version and speaks CDP over one websocket, recording what the proxy sends it.
    private sealed class FakeCdpServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Channel<JsonNode> _received = Channel.CreateUnbounded<JsonNode>();
        private readonly TaskCompletionSource<WebSocket> _socket = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        private FakeCdpServer(int port)
        {
            Endpoint = DevTools.Endpoint(port);
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _loop = AcceptAsync();
        }

        public Uri Endpoint { get; }

        public static FakeCdpServer Start() => new(DevTools.FreeLoopbackPort());

        public async Task SendAsync(JsonObject message, CancellationToken ct)
        {
            var socket = await _socket.Task.WaitAsync(Wait, ct);
            await socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, ct);
        }

        public async Task<JsonNode> ReceiveAsync(CancellationToken ct) => await _received.Reader.ReadAsync(ct).AsTask().WaitAsync(Wait, ct);

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Close();
            await _loop;
        }

        private async Task AcceptAsync()
        {
            while (true)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }

                if (context.Request.IsWebSocketRequest)
                {
                    _ = ServeSocketAsync(context);
                    continue;
                }

                var body = Encoding.UTF8.GetBytes($$"""{"Browser": "Lightpanda/1.0", "webSocketDebuggerUrl": "ws://{{Endpoint.Authority}}/"}""");
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            }
        }

        private async Task ServeSocketAsync(HttpListenerContext context)
        {
            try
            {
                var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
                _socket.TrySetResult(socket);
                var buffer = new byte[64 * 1024];
                while (!_stop.IsCancellationRequested)
                {
                    var length = 0;
                    ValueWebSocketReceiveResult result;
                    do
                    {
                        result = await socket.ReceiveAsync(buffer.AsMemory(length), _stop.Token);
                        length += result.Count;
                    }
                    while (!result.EndOfMessage);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }

                    _received.Writer.TryWrite(JsonNode.Parse(buffer.AsSpan(0, length))!);
                }
            }
            catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or HttpListenerException or ObjectDisposedException)
            {
            }
        }
    }
}
