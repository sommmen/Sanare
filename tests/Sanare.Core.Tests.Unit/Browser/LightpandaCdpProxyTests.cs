using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Sanare.Core.Browser;
using Sanare.Core.Throttling;

namespace Sanare.Core.Tests.Unit.Browser;

public sealed class LightpandaCdpProxyTests
{
    private static readonly Uri Site = new("https://example.test/page");

    private static HostRateLimiter Limiter(TimeSpan? minDelay = null) =>
        new(new RateLimitOptions { MinDelay = minDelay ?? TimeSpan.Zero, Jitter = TimeSpan.Zero });

    [Fact]
    public async Task Http_ForwardsTheVersionDocumentWithTheBrowsersAddressRewrittenToTheProxys()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = new FakeCdpBrowser();
        await using var proxy = LightpandaCdpProxy.Start(browser.Port, Limiter());

        var version = await new HttpClient().GetStringAsync(new Uri(DevTools.Endpoint(proxy.Port), "json/version"), ct);

        Assert.Contains($"ws://127.0.0.1:{proxy.Port}/", version, StringComparison.Ordinal);
        Assert.DoesNotContain(browser.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), version, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AttachedPage_EnablesDocumentInterceptionOnItsSessionBeforeTheClientHearsOfIt()
    {
        await using var rig = await Rig.StartAsync(Limiter());

        await rig.AttachPageAsync("S1", "T1");

        var enable = await rig.Browser.NextCommandAsync();
        Assert.Equal("Fetch.enable", enable.GetProperty("method").GetString());
        Assert.Equal("S1", enable.GetProperty("sessionId").GetString());
        var patterns = enable.GetProperty("params").GetProperty("patterns").EnumerateArray().ToList();
        Assert.All(patterns, pattern => Assert.Equal("Document", pattern.GetProperty("resourceType").GetString()));
        Assert.Equal(["Request", "Response"], patterns.Select(pattern => pattern.GetProperty("requestStage").GetString()));
        Assert.Contains("Target.attachedToTarget", await rig.ClientReceiveAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASecondSessionOnTheSamePage_DoesNotEnableInterceptionAgain()
    {
        await using var rig = await Rig.StartAsync(Limiter());
        await rig.AttachPageAsync("S1", "T1");
        await rig.Browser.NextCommandAsync();

        await rig.AttachPageAsync("S2", "T1");

        Assert.True(await rig.Browser.ReceivesNothingAsync(TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public async Task Navigation_ToAHostWithAFreeTurnIsContinuedAndNeverReachesTheClient()
    {
        var limiter = Limiter();
        await using var rig = await Rig.StartAsync(limiter);
        await rig.AttachPageAsync("S1", "T1");
        await rig.Browser.NextCommandAsync();
        await rig.ClientReceiveAsync();

        await rig.Browser.PushAsync(Paused("S1", "INT-1", Site));

        var command = await rig.Browser.NextCommandAsync();
        Assert.Equal("Fetch.continueRequest", command.GetProperty("method").GetString());
        Assert.Equal("INT-1", command.GetProperty("params").GetProperty("requestId").GetString());
        Assert.Equal("S1", command.GetProperty("sessionId").GetString());
        Assert.Equal(1, limiter.GetStatistics(Site).Requests);
        await rig.Browser.PushAsync("""{"method":"Page.frameNavigated","params":{}}""");
        Assert.Contains("Page.frameNavigated", await rig.ClientReceiveAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Navigation_WaitsForItsHostsTurnBehindAnEarlierOne()
    {
        await using var rig = await Rig.StartAsync(Limiter(TimeSpan.FromMilliseconds(600)));
        await rig.AttachPageAsync("S1", "T1");
        await rig.Browser.NextCommandAsync();
        await rig.Browser.PushAsync(Paused("S1", "INT-1", Site));
        await rig.Browser.NextCommandAsync();
        var waited = Stopwatch.StartNew();

        await rig.Browser.PushAsync(Paused("S1", "INT-2", Site));
        var second = await rig.Browser.NextCommandAsync();

        Assert.Equal("INT-2", second.GetProperty("params").GetProperty("requestId").GetString());
        Assert.True(waited.Elapsed >= TimeSpan.FromMilliseconds(400), $"The second navigation was released after {waited.Elapsed}.");
    }

    [Fact]
    public async Task Navigation_ToAPausedHostIsAnsweredWithALocal429AndNeverContactsTheSite()
    {
        var limiter = Limiter();
        limiter.RecordResponse(Site, 429, "120");
        await using var rig = await Rig.StartAsync(limiter);
        await rig.AttachPageAsync("S1", "T1");
        await rig.Browser.NextCommandAsync();

        await rig.Browser.PushAsync(Paused("S1", "INT-1", Site));

        var command = await rig.Browser.NextCommandAsync();
        Assert.Equal("Fetch.fulfillRequest", command.GetProperty("method").GetString());
        var parameters = command.GetProperty("params");
        Assert.Equal(429, parameters.GetProperty("responseCode").GetInt32());
        Assert.Contains(parameters.GetProperty("responseHeaders").EnumerateArray(), header =>
            header.GetProperty("name").GetString() == "Retry-After" && int.Parse(header.GetProperty("value").GetString()!, System.Globalization.CultureInfo.InvariantCulture) > 0);
        Assert.Contains("Sanare paused requests to example.test", Encoding.UTF8.GetString(Convert.FromBase64String(parameters.GetProperty("body").GetString()!)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Response_With429PausesTheHostForEveryOtherSurface()
    {
        var limiter = Limiter();
        await using var rig = await Rig.StartAsync(limiter);
        await rig.AttachPageAsync("S1", "T1");
        await rig.Browser.NextCommandAsync();

        await rig.Browser.PushAsync(Paused("S1", "INT-1", Site, status: 429, retryAfter: "90"));

        var command = await rig.Browser.NextCommandAsync();
        Assert.Equal("Fetch.continueRequest", command.GetProperty("method").GetString());
        Assert.True(limiter.Cooldown(Site) > TimeSpan.FromSeconds(60), limiter.Cooldown(Site).ToString());
        Assert.Equal(1, limiter.GetStatistics(Site).ThrottleResponses[429]);
    }

    [Fact]
    public async Task Navigation_ToANonHttpUrlIsContinuedWithoutTakingATurn()
    {
        var limiter = Limiter();
        await using var rig = await Rig.StartAsync(limiter);
        await rig.AttachPageAsync("S1", "T1");
        await rig.Browser.NextCommandAsync();

        await rig.Browser.PushAsync(Paused("S1", "INT-1", new Uri("about:blank")));

        Assert.Equal("Fetch.continueRequest", (await rig.Browser.NextCommandAsync()).GetProperty("method").GetString());
        Assert.Equal(0, limiter.GetTotalStatistics().Requests);
    }

    [Fact]
    public async Task ClientFetchCommands_AreAnsweredLocallyAndNotForwarded()
    {
        await using var rig = await Rig.StartAsync(Limiter());

        await rig.ClientSendAsync("""{"id":7,"method":"Fetch.disable","sessionId":"S1"}""");
        var disabled = JsonDocument.Parse(await rig.ClientReceiveAsync()).RootElement;
        await rig.ClientSendAsync("""{"id":8,"method":"Fetch.fulfillRequest","params":{"requestId":"x","responseCode":200}}""");
        var refused = JsonDocument.Parse(await rig.ClientReceiveAsync()).RootElement;

        Assert.Equal(7, disabled.GetProperty("id").GetInt32());
        Assert.Equal("S1", disabled.GetProperty("sessionId").GetString());
        Assert.True(disabled.TryGetProperty("result", out _));
        Assert.Equal(8, refused.GetProperty("id").GetInt32());
        Assert.True(refused.TryGetProperty("error", out _));
        Assert.True(await rig.Browser.ReceivesNothingAsync(TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public async Task OtherClientCommands_AreRelayedUnchangedAndTheirRepliesComeBack()
    {
        await using var rig = await Rig.StartAsync(Limiter());

        await rig.ClientSendAsync("""{"id":1,"method":"Page.navigate","params":{"url":"https://example.test/"},"sessionId":"S1"}""");
        var command = await rig.Browser.NextCommandAsync();
        await rig.Browser.PushAsync("""{"id":1,"result":{"frameId":"F"},"sessionId":"S1"}""");

        Assert.Equal("Page.navigate", command.GetProperty("method").GetString());
        Assert.Contains("\"frameId\":\"F\"", await rig.ClientReceiveAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReplyNestedDeeperThanJsonDocumentAllows_StillReachesTheClient()
    {
        await using var rig = await Rig.StartAsync(Limiter());
        var value = new string('[', 200) + new string(']', 200);

        await rig.Browser.PushAsync($$$"""{"id":3,"result":{"value":{{{value}}}}}""");

        Assert.Contains("\"id\":3", await rig.ClientReceiveAsync(), StringComparison.Ordinal);
    }

    private static string Paused(string session, string requestId, Uri url, int? status = null, string? retryAfter = null)
    {
        var response = status is { } code
            ? $$$""","responseStatusCode":{{{code}}},"responseHeaders":[{"name":"Retry-After","value":"{{{retryAfter}}}"}]"""
            : string.Empty;
        return $$$"""{"method":"Fetch.requestPaused","sessionId":"{{{session}}}","params":{"requestId":"{{{requestId}}}","request":{"url":"{{{url}}}"},"resourceType":"Document"{{{response}}}}}""";
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly ClientWebSocket _client = new();
        private readonly LightpandaCdpProxy _proxy;

        private Rig(FakeCdpBrowser browser, LightpandaCdpProxy proxy)
        {
            Browser = browser;
            _proxy = proxy;
        }

        public FakeCdpBrowser Browser { get; }

        public static async Task<Rig> StartAsync(HostRateLimiter limiter)
        {
            var browser = new FakeCdpBrowser();
            var rig = new Rig(browser, LightpandaCdpProxy.Start(browser.Port, limiter));
            try
            {
                await rig._client.ConnectAsync(new Uri($"ws://127.0.0.1:{rig._proxy.Port}/"), TestContext.Current.CancellationToken);
            }
            catch
            {
                await rig.DisposeAsync();
                throw;
            }

            return rig;
        }

        public Task AttachPageAsync(string session, string target) => Browser.PushAsync(
            $$$"""{"method":"Target.attachedToTarget","params":{"sessionId":"{{{session}}}","targetInfo":{"targetId":"{{{target}}}","type":"page","url":"about:blank"} }}""");

        public Task ClientSendAsync(string json) =>
            _client.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, TestContext.Current.CancellationToken);

        public async Task<string> ClientReceiveAsync()
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var buffer = new byte[16 * 1024];
            var result = await _client.ReceiveAsync(buffer, timeout.Token);
            return Encoding.UTF8.GetString(buffer, 0, result.Count);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Abort();
            _client.Dispose();
            await _proxy.DisposeAsync();
            await Browser.DisposeAsync();
        }
    }
}
