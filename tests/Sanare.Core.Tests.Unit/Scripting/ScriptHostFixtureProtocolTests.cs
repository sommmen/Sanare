using System.Text.Json;
using Sanare.ScriptHost;

namespace Sanare.Core.Tests.Unit.Scripting;

public class ScriptHostFixtureProtocolTests
{
    private static readonly FixturePayload Payload = new(
        "http://shop.example/products/1",
        "<html></html>",
        [new FixtureResponsePayload("http://shop.example/api/price?id=1", "application/json", 200, [1, 2, 3])]);

    private static ScriptRequest Request(FixturePayload? fixture) =>
        new("http://127.0.0.1:1", "http://shop.example/products/1", "return \"{}\";", 1000, Fixture: fixture);

    [Fact]
    public void ScriptRequest_RoundTripsAFixtureWithResponseBytesAsBase64()
    {
        var json = JsonSerializer.Serialize(Request(Payload));

        using var document = JsonDocument.Parse(json);
        var response = Assert.Single(document.RootElement.GetProperty("Fixture").GetProperty("Responses").EnumerateArray());
        Assert.Equal("AQID", response.GetProperty("Body").GetString());

        var back = JsonSerializer.Deserialize<ScriptRequest>(json)!;
        Assert.Equal(Payload.Url, back.Fixture!.Url);
        Assert.Equal(Payload.Html, back.Fixture.Html);
        Assert.Equal([1, 2, 3], back.Fixture.Responses![0].Body);
    }

    [Fact]
    public void ScriptRequest_RoundTripsWithoutAFixtureForLiveCallersAndOlderJson()
    {
        var older = """{"Endpoint":"http://127.0.0.1:1","Url":"http://example.test/","Script":"return 1;","TimeoutMilliseconds":5}""";

        Assert.Null(JsonSerializer.Deserialize<ScriptRequest>(older)!.Fixture);
        Assert.Null(JsonSerializer.Deserialize<ScriptRequest>(JsonSerializer.Serialize(Request(null)))!.Fixture);
    }

    [Fact]
    public void ScriptResponse_RoundTripsWithoutTheFixtureMembersForOlderHosts()
    {
        var older = """{"Output":"{}","Failure":null,"Message":null,"NavigationStatus":200,"NavigationUrl":"http://example.test/"}""";

        var response = JsonSerializer.Deserialize<ScriptResponse>(older)!;

        Assert.Equal(0, response.AbortedRequests);
        Assert.False(response.OfflineBlocked);
    }

    [Fact]
    public void ScriptResponse_CarriesTheAbortCountAndTheBlockFlag()
    {
        var json = JsonSerializer.Serialize(new ScriptResponse("{}", null, null, null, null, AbortedRequests: 3, OfflineBlocked: true));

        var response = JsonSerializer.Deserialize<ScriptResponse>(json)!;

        Assert.Equal(3, response.AbortedRequests);
        Assert.True(response.OfflineBlocked);
    }
}

public class FixtureRouterTests
{
    private static readonly FixturePayload Payload = new(
        "http://shop.example/products/1",
        "<html><body>hi</body></html>",
        [
            new FixtureResponsePayload("http://shop.example/api/price?id=1", "application/json", 200, [123, 125]),
            new FixtureResponsePayload("http://shop.example/api/gone", "application/json", 404, []),
        ]);

    [Fact]
    public void Decide_FulfilsTheMainNavigationAsHtml()
    {
        var router = new FixtureRouter(Payload);

        var decision = router.Decide("http://shop.example/products/1", "GET", isNavigation: true, isMainFrame: true);

        Assert.True(decision.Fulfil);
        Assert.Equal(200, decision.Status);
        Assert.Equal("text/html; charset=utf-8", decision.ContentType);
        Assert.Equal("<html><body>hi</body></html>", System.Text.Encoding.UTF8.GetString(decision.Body!));
        Assert.Equal(0, router.AbortedRequests);
        Assert.False(router.OfflineBlocked);
    }

    [Fact]
    public void Decide_IgnoresTheFragmentWhenMatchingTheMainNavigation()
    {
        var router = new FixtureRouter(Payload);

        Assert.True(router.Decide("http://shop.example/products/1#reviews", "GET", true, true).Fulfil);
    }

    [Fact]
    public void Decide_FulfilsAListedResponseWithItsStatusAndContentType()
    {
        var router = new FixtureRouter(Payload);

        var price = router.Decide("http://shop.example/api/price?id=1", "GET", isNavigation: false, isMainFrame: true);
        var gone = router.Decide("http://shop.example/api/gone", "GET", isNavigation: false, isMainFrame: true);

        Assert.True(price.Fulfil);
        Assert.Equal("application/json", price.ContentType);
        Assert.Equal([123, 125], price.Body);
        Assert.Equal(404, gone.Status);
        Assert.Equal(0, router.AbortedRequests);
    }

    [Theory]
    [InlineData("http://shop.example/api/price?id=2")]
    [InlineData("http://shop.example/api/price")]
    [InlineData("http://other.example/products/1")]
    [InlineData("https://shop.example/products/1")]
    [InlineData("http://shop.example:8080/products/1")]
    public void Decide_AbortsAndCountsAnythingElseWithoutFlaggingASubresource(string url)
    {
        var router = new FixtureRouter(Payload);

        var decision = router.Decide(url, "GET", isNavigation: false, isMainFrame: true);

        Assert.False(decision.Fulfil);
        Assert.Equal(1, router.AbortedRequests);
        Assert.False(router.OfflineBlocked);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("HEAD")]
    public void Decide_AbortsANonGetRequestEvenForAListedUrl(string method)
    {
        var router = new FixtureRouter(Payload);

        Assert.False(router.Decide("http://shop.example/products/1", method, true, true).Fulfil);
        Assert.False(router.Decide("http://shop.example/api/price?id=1", method, false, true).Fulfil);
        Assert.Equal(2, router.AbortedRequests);
    }

    [Fact]
    public void Decide_FlagsAnAbortedMainFrameNavigationAsABlockThatStaysSet()
    {
        var router = new FixtureRouter(Payload);

        Assert.False(router.Decide("http://shop.example/other", "GET", isNavigation: true, isMainFrame: true).Fulfil);
        Assert.True(router.OfflineBlocked);

        Assert.True(router.Decide("http://shop.example/products/1", "GET", true, true).Fulfil);
        Assert.True(router.OfflineBlocked);
        Assert.Equal(1, router.AbortedRequests);
    }

    [Fact]
    public void Decide_OnlyCountsAnAbortedIframeNavigation()
    {
        var router = new FixtureRouter(Payload);

        Assert.False(router.Decide("http://ads.example/frame", "GET", isNavigation: true, isMainFrame: false).Fulfil);

        Assert.Equal(1, router.AbortedRequests);
        Assert.False(router.OfflineBlocked);
    }

    [Fact]
    public void Decide_DoesNotServeThePageHtmlToASubresourceRequestForTheSameUrl()
    {
        var router = new FixtureRouter(Payload);

        Assert.False(router.Decide("http://shop.example/products/1", "GET", isNavigation: false, isMainFrame: true).Fulfil);
        Assert.Equal(1, router.AbortedRequests);
    }

    [Fact]
    public void Decide_CountsConcurrentAbortsWithoutLosingAny()
    {
        var router = new FixtureRouter(Payload);

        Parallel.For(0, 1000, index => router.Decide($"http://shop.example/x/{index}", "GET", false, true));

        Assert.Equal(1000, router.AbortedRequests);
    }

    [Fact]
    public void Block_FlagsTheRunWithoutCountingARequest()
    {
        var router = new FixtureRouter(Payload);

        router.Block();

        Assert.True(router.OfflineBlocked);
        Assert.Equal(0, router.AbortedRequests);
    }
}

public class OfflineScriptHttpTests
{
    private sealed class ThrowingGate : IHttpGate
    {
        public Task<string?> AdmitAsync(Uri url, CancellationToken cancellationToken) => throw new InvalidOperationException("the gate was asked");

        public Task<string?> ReportAsync(Uri url, int status, IReadOnlyDictionary<string, string> headers, string text, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("the gate was asked");
    }

    [Fact]
    public async Task GetJsonAsync_RefusesBeforeAnyGateOrFetchAndFlagsTheRun()
    {
        var router = new FixtureRouter(new FixturePayload("http://shop.example/", ""));
        var http = ScriptHttp.Offline(router, CancellationToken.None);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => http.GetJsonAsync("http://shop.example/api"));

        Assert.StartsWith(ScriptProtocol.OfflineMessage, exception.Message, StringComparison.Ordinal);
        Assert.True(router.OfflineBlocked);
    }

    [Fact]
    public async Task GetPdfTextAsync_RefusesBeforeAnyGateOrFetchAndFlagsTheRun()
    {
        var router = new FixtureRouter(new FixturePayload("http://shop.example/", ""));
        var http = ScriptHttp.Offline(router, CancellationToken.None);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => http.GetPdfTextAsync("http://shop.example/a.pdf"));

        Assert.StartsWith(ScriptProtocol.OfflineMessage, exception.Message, StringComparison.Ordinal);
        Assert.True(router.OfflineBlocked);
    }

    [Fact]
    public async Task GetJsonAsync_StillRefusesWhenTheArgumentIsInvalidSoTheFlagIsNeverSkipped()
    {
        var router = new FixtureRouter(new FixturePayload("http://shop.example/", ""));
        var http = ScriptHttp.Offline(router, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() => http.GetJsonAsync("not a url"));

        Assert.True(router.OfflineBlocked);
    }

    [Fact]
    public async Task ALiveScriptHttpStillGoesThroughItsGate()
    {
        var http = new ScriptHttp((_, _, _) => throw new InvalidOperationException("fetch"), new ThrowingGate(), CancellationToken.None);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => http.GetJsonAsync("http://shop.example/api"));

        Assert.Equal("the gate was asked", exception.Message);
    }
}

public class OfflineScriptGuardTests
{
    private static IReadOnlyList<string> Prepare(string script, bool offline) => ScriptCompiler.Prepare(script, out _, offline);

    [Theory]
    [InlineData("""await Page.RouteAsync("**/*", route => route.ContinueAsync()); return "{}";""")]
    [InlineData("""await Page.UnrouteAsync("**/*"); return "{}";""")]
    [InlineData("""await Page.RouteWebSocketAsync("**/*", route => route.ConnectToServer()); return "{}";""")]
    [InlineData("""await Page.UnrouteAllAsync(); return "{}";""")]
    public void Prepare_RefusesPageRoutingOnAFixtureRun(string script)
    {
        Assert.Empty(Prepare(script, offline: false));
        Assert.NotEmpty(Prepare(script, offline: true));
    }

    [Theory]
    [InlineData("""await Page.Context.UnrouteAllAsync(); return "{}";""")]
    [InlineData("""await Page.Context.RouteAsync("**/*", route => route.ContinueAsync()); return "{}";""")]
    [InlineData("""var request = Page.Context.APIRequest; return "{}";""")]
    public void Prepare_NeverLetsAScriptReachTheContextRoutesOrItsRequestApi(string script)
    {
        Assert.NotEmpty(Prepare(script, offline: false));
        Assert.NotEmpty(Prepare(script, offline: true));
    }

    [Fact]
    public void Prepare_StillAcceptsAnOrdinaryScriptOnAFixtureRun() =>
        Assert.Empty(Prepare("""await Page.GotoAsync(Url); return JsonSerializer.Serialize(new { title = await Page.TitleAsync() });""", offline: true));
}
