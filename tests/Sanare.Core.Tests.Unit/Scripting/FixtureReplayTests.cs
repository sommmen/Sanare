using System.Text.Json;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;

namespace Sanare.Core.Tests.Unit.Scripting;

public class FixtureReplayTests
{
    private static readonly Uri Page = new("http://shop.example/products/1");

    private static FixtureReplay Replay(IReadOnlyList<FixtureResponse>? responses = null) => new(Page, "<html></html>", responses);

    [Fact]
    public void Validate_AcceptsAPageWithSameOriginResponses() =>
        Replay([new FixtureResponse(new Uri("http://shop.example/api/price?id=1"), "application/json", [1, 2, 3])]).Validate();

    [Theory]
    [InlineData("/products/1")]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://shop.example/x")]
    public void Validate_RefusesAUrlThatIsNotAbsoluteHttpOrHttps(string url)
    {
        var fixture = new FixtureReplay(Uri.TryCreate(url, UriKind.RelativeOrAbsolute, out var uri) ? uri : Page, "<html></html>");

        Assert.Throws<ArgumentException>(fixture.Validate);
    }

    [Fact]
    public void Validate_RefusesMissingHtml() =>
        Assert.Throws<ArgumentNullException>(new FixtureReplay(Page, null!).Validate);

    [Theory]
    [InlineData("http://other.example/api")]
    [InlineData("https://shop.example/api")]
    [InlineData("http://shop.example:8080/api")]
    public void Validate_RefusesAResponseFromAnotherOrigin(string url)
    {
        var fixture = Replay([new FixtureResponse(new Uri(url), "application/json", [])]);

        var exception = Assert.Throws<ArgumentException>(fixture.Validate);

        Assert.Contains("origin", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_RefusesTwoResponsesForOneUrlOrOneForThePageItself()
    {
        var api = new Uri("http://shop.example/api");
        Assert.Throws<ArgumentException>(Replay([new(api, "application/json", []), new(api, "text/plain", [])]).Validate);
        Assert.Throws<ArgumentException>(Replay([new(Page, "application/json", [])]).Validate);
    }

    [Theory]
    [InlineData(99)]
    [InlineData(600)]
    public void Validate_RefusesAStatusOutsideTheHttpRange(int status) =>
        Assert.Throws<ArgumentOutOfRangeException>(Replay([new(new Uri("http://shop.example/api"), "application/json", [], status)]).Validate);

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("text/plain\r\nSet-Cookie: x=1")]
    public void Validate_RefusesAContentTypeThatIsBlankOrHasLineBreaks(string contentType) =>
        Assert.Throws<ArgumentException>(Replay([new(new Uri("http://shop.example/api"), contentType, [])]).Validate);

    [Fact]
    public void Validate_RefusesAResponseUrlWithAFragmentBecauseNoRequestCarriesOne() =>
        Assert.Throws<ArgumentException>(Replay([new(new Uri("http://shop.example/api#x"), "application/json", [])]).Validate);

    [Fact]
    public void Validate_RefusesAFixtureOverTheSizeLimit() =>
        Assert.Throws<ArgumentException>(Replay([new(new Uri("http://shop.example/api"), "application/octet-stream", new byte[FixtureReplay.MaxTotalBytes])]).Validate);

    [Fact]
    public async Task RunOnFixtureAsync_ValidatesTheFixtureBeforeAnythingIsLaunchedOrRefused()
    {
        await using var runner = new PlaywrightScriptRunner(new FakeSession(BrowserProtocol.WebDriverBiDi));

        await Assert.ThrowsAsync<ArgumentException>(() => runner.RunOnFixtureAsync(
            "return \"{}\";",
            new FixtureReplay(new Uri("/relative", UriKind.Relative), "<html></html>"),
            SchemaJson.Parse("""{ "type": "object" }"""),
            cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RunOnFixtureAsync_RefusesABiDiBrowserBeforeLaunchingAnything()
    {
        await using var runner = new PlaywrightScriptRunner(new FakeSession(BrowserProtocol.WebDriverBiDi));

        var exception = await Assert.ThrowsAsync<NotSupportedException>(() => runner.RunOnFixtureAsync(
            "return \"{}\";",
            Replay(),
            SchemaJson.Parse("""{ "type": "object" }"""),
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("CDP", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(typeof(CamoufoxBrowserSession))]
    [InlineData(typeof(LightpandaBrowserSession))]
    public async Task RunOnFixtureAsync_RefusesCamoufoxAndLightpandaBeforeLaunchingAnything(Type sessionType)
    {
        // The real sessions start processes in their factory; an uninitialized instance reaches the same type check with nothing running.
        var session = (IBrowserSession)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(sessionType);
        await using var runner = new PlaywrightScriptRunner(session);

        var exception = await Assert.ThrowsAsync<NotSupportedException>(() => runner.RunOnFixtureAsync(
            "return \"{}\";",
            Replay(),
            SchemaJson.Parse("""{ "type": "object" }"""),
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains(sessionType.Name, exception.Message, StringComparison.Ordinal);
        Assert.Contains("cannot replay a fixture in isolation", exception.Message, StringComparison.Ordinal);
    }
    private sealed class FakeSession(BrowserProtocol protocol) : IBrowserSession
    {
        public BrowserProtocol Protocol => protocol;

        public Uri Endpoint => new("http://127.0.0.1:1");

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void FixtureNetworkBlockedMessage_IsTheTextTheHostReports() =>
        Assert.Equal(Sanare.ScriptHost.ScriptProtocol.OfflineMessage, ScriptBrokenException.FixtureNetworkBlockedMessage);

    [Fact]
    public void ToFixtureRun_ReturnsValidatedDataWithTheAbortCount()
    {
        var response = new Sanare.ScriptHost.ScriptResponse("""{"name":"Widget"}""", null, null, null, null, AbortedRequests: 3);

        var run = PlaywrightScriptRunner.ToFixtureRun(response, SchemaJson.Parse("""{"type":"object","properties":{"name":{"type":"string"}}}"""));

        Assert.Equal("Widget", run.Data.GetProperty("name").GetString());
        Assert.Equal(3, run.AbortedRequests);
    }

    [Fact]
    public void ToFixtureRun_FailsAsFixtureNetworkBlockedEvenWhenTheScriptSucceeded()
    {
        var response = new Sanare.ScriptHost.ScriptResponse("""{"name":"Widget"}""", null, null, null, null, AbortedRequests: 2, OfflineBlocked: true);

        var exception = Assert.Throws<ScriptBrokenException>(() => PlaywrightScriptRunner.ToFixtureRun(response, SchemaJson.Parse("""{"type":"object"}""")));

        Assert.Equal(ScriptFailure.FixtureNetworkBlocked, exception.Failure);
        Assert.StartsWith(ScriptBrokenException.FixtureNetworkBlockedMessage, exception.Message, StringComparison.Ordinal);
        Assert.Equal(2, exception.AbortedRequests);
    }

    [Fact]
    public void ToFixtureRun_PrefersTheBlockOverTheScriptsOwnFailure()
    {
        var response = new Sanare.ScriptHost.ScriptResponse(null, Sanare.ScriptHost.HostFailure.Runtime, "The script failed: net::ERR_FAILED", null, null, AbortedRequests: 1, OfflineBlocked: true);

        var exception = Assert.Throws<ScriptBrokenException>(() => PlaywrightScriptRunner.ToFixtureRun(response, SchemaJson.Parse("""{"type":"object"}""")));

        Assert.Equal(ScriptFailure.FixtureNetworkBlocked, exception.Failure);
    }

    [Theory]
    [InlineData("Compilation", ScriptFailure.Compilation)]
    [InlineData("Runtime", ScriptFailure.Runtime)]
    [InlineData("Timeout", ScriptFailure.Timeout)]
    public void ToFixtureRun_KeepsTheEstablishedCategoryOfOrdinaryFailures(string host, ScriptFailure expected)
    {
        var response = new Sanare.ScriptHost.ScriptResponse(null, Enum.Parse<Sanare.ScriptHost.HostFailure>(host), "boom", null, null, AbortedRequests: 4);

        var exception = Assert.Throws<ScriptBrokenException>(() => PlaywrightScriptRunner.ToFixtureRun(response, SchemaJson.Parse("""{"type":"object"}""")));

        Assert.Equal(expected, exception.Failure);
        Assert.Equal(4, exception.AbortedRequests);
    }

    [Fact]
    public void ToFixtureRun_KeepsTheCategoryAndCountWhenTheOutputIsInvalid()
    {
        var response = new Sanare.ScriptHost.ScriptResponse("not json", null, null, null, null, AbortedRequests: 5);

        var exception = Assert.Throws<ScriptBrokenException>(() => PlaywrightScriptRunner.ToFixtureRun(response, SchemaJson.Parse("""{"type":"object"}""")));

        Assert.Equal(ScriptFailure.InvalidOutput, exception.Failure);
        Assert.Equal(5, exception.AbortedRequests);
    }

    [Fact]
    public void ToFixtureRun_IgnoresAThrottleStatusBecauseNothingWasFetched()
    {
        var response = new Sanare.ScriptHost.ScriptResponse("""{"name":"Widget"}""", null, null, 429, "http://shop.example/products/1");

        var run = PlaywrightScriptRunner.ToFixtureRun(response, SchemaJson.Parse("""{"type":"object"}"""));

        Assert.Equal(JsonValueKind.Object, run.Data.ValueKind);
    }
}
