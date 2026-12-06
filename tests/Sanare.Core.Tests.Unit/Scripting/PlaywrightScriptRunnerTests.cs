using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Throttling;

namespace Sanare.Core.Tests.Unit.Scripting;

public class PlaywrightScriptRunnerTests
{
    private sealed record Product(string? Name, decimal? Price);

    [Fact]
    public void Compile_AcceptsAScriptUsingTheGlobals() =>
        Assert.Empty(PlaywrightScriptRunner.Compile("""
            await Page.GotoAsync(Url);
            var name = await Page.Locator("h1").First.TextContentAsync();
            return JsonSerializer.Serialize(new { name });
            """));

    [Fact]
    public void Compile_ReportsErrorsWithTheirLocation()
    {
        var errors = PlaywrightScriptRunner.Compile("return Page.NoSuchMethod();");

        Assert.Single(errors);
        Assert.Contains("NoSuchMethod", errors[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_ReturnsMatchingOutput()
    {
        var data = PlaywrightScriptRunner.Validate("""{"name":"Widget","price":null}""", SchemaJson.Create<Product>());

        Assert.Equal("Widget", data.GetProperty("name").GetString());
    }

    [Theory]
    [InlineData("not json", ScriptFailure.InvalidOutput)]
    [InlineData(null, ScriptFailure.InvalidOutput)]
    [InlineData("""{"price":"cheap"}""", ScriptFailure.InvalidOutput)]
    [InlineData("""{"name":null,"price":null}""", ScriptFailure.NoData)]
    public void Validate_FlagsBrokenOutput(string? output, ScriptFailure failure)
    {
        var exception = Assert.Throws<ScriptBrokenException>(() => PlaywrightScriptRunner.Validate(output, SchemaJson.Create<Product>()));

        Assert.Equal(failure, exception.Failure);
    }

    [Fact]
    public void Validate_FlagsFieldsThatWereFilledWhenTheScriptWasWrittenButAreNowEmpty()
    {
        var exception = Assert.Throws<ScriptBrokenException>(() =>
            PlaywrightScriptRunner.Validate("""{"name":"Widget","price":null}""", SchemaJson.Create<Product>(), ["$.name", "$.price"]));

        Assert.Equal(ScriptFailure.MissingFields, exception.Failure);
        Assert.Contains("$.price", exception.Message, StringComparison.Ordinal);
    }

    // ReSharper disable once NotAccessedPositionalProperty.Local - read reflectively by SchemaJson
    private sealed record ListedProduct(string Name, decimal? Price);

    // ReSharper disable once NotAccessedPositionalProperty.Local - read reflectively by SchemaJson
    private sealed record CategoryPage(List<ListedProduct> Products);

    [Fact]
    public void Validate_AcceptsAListPageAndReadsEveryItem()
    {
        var data = PlaywrightScriptRunner.Validate(
            """{"products":[{"name":"A","price":9.5},{"name":"B","price":null}]}""",
            SchemaJson.Create<CategoryPage>(),
            ["$.products"]);

        Assert.Equal(["A", "B"], data.GetProperty("products").EnumerateArray().Select(item => item.GetProperty("name").GetString()));
    }

    [Fact]
    public void Validate_NamesTheListItemThatBreaksTheSchema()
    {
        var exception = Assert.Throws<ScriptBrokenException>(() => PlaywrightScriptRunner.Validate(
            """{"products":[{"name":"A","price":1},{"name":"B","price":"free"}]}""",
            SchemaJson.Create<CategoryPage>()));

        Assert.Equal(ScriptFailure.InvalidOutput, exception.Failure);
        Assert.Contains("$.products[1].price", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_FlagsAListPageWhoseItemsDisappeared()
    {
        var exception = Assert.Throws<ScriptBrokenException>(() =>
            PlaywrightScriptRunner.Validate("""{"products":[]}""", SchemaJson.Create<CategoryPage>(), ["$.products"]));

        Assert.Equal(ScriptFailure.RequiredFieldEmpty, exception.Failure);
        Assert.Contains("$.products", exception.Message, StringComparison.Ordinal);
    }

    private static readonly JsonElement TitledSchema = SchemaJson.Parse("""
        {"type":"object","required":["title"],"properties":{"title":{"type":["string","null"]},"price":{"type":["number","null"]},
          "products":{"type":["array","null"],"items":{"type":"object","required":["name"],"properties":{"name":{"type":["string","null"]}}}}}}
        """);

    [Theory]
    [InlineData("""{"title":null,"price":5}""", "$.title")]
    [InlineData("""{"title":"  ","price":5}""", "$.title")]
    [InlineData("""{"title":null,"price":null}""", "$.title")]
    [InlineData("""{"title":"T","products":[{"name":"A"},{"name":""}]}""", "$.products[1].name")]
    public void Validate_FlagsAnEmptyRequiredFieldBeforeAnEmptyResult(string output, string path)
    {
        var exception = Assert.Throws<ScriptBrokenException>(() => PlaywrightScriptRunner.Validate(output, TitledSchema));

        Assert.Equal(ScriptFailure.RequiredFieldEmpty, exception.Failure);
        Assert.StartsWith($"Required fields are empty: {path}.", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_NamesEveryEmptyRequiredField()
    {
        var exception = Assert.Throws<ScriptBrokenException>(() =>
            PlaywrightScriptRunner.Validate("""{"title":"","products":[{"name":null}]}""", TitledSchema));

        Assert.StartsWith("Required fields are empty: $.title, $.products[0].name.", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_AcceptsEmptyOptionalFieldsAndSkipsOptionalPaths()
    {
        PlaywrightScriptRunner.Validate("""{"title":"T","price":null,"products":null}""", TitledSchema);
        PlaywrightScriptRunner.Validate("""{"title":null,"price":5}""", TitledSchema, optionalPaths: ["$.title"]);
    }

    [Fact]
    public void Validate_StillReportsAnAbsentRequiredKeyAsInvalidOutput()
    {
        var exception = Assert.Throws<ScriptBrokenException>(() => PlaywrightScriptRunner.Validate("""{"price":5}""", TitledSchema));

        Assert.Equal(ScriptFailure.InvalidOutput, exception.Failure);
        Assert.Contains("$.title is required.", exception.Message, StringComparison.Ordinal);
    }

    private static readonly JsonElement PlausibleSchema = SchemaJson.Parse("""
        {"type":"object","required":["sku"],"properties":{"sku":{"type":"string","pattern":"^[A-Z]+$"},
          "price":{"type":["number","null"],"minimum":50,"maximum":5000}}}
        """);

    [Fact]
    public void Validate_AcceptsAnImplausibleOptionalValueAndKeepsIt()
    {
        var data = PlaywrightScriptRunner.Validate("""{"sku":"ABC","price":3}""", PlausibleSchema);

        Assert.Equal(3, data.GetProperty("price").GetInt32());
    }

    [Theory]
    [InlineData("""{"sku":"abc","price":100}""")]
    [InlineData("""{"sku":"ABC","price":"cheap"}""")]
    public void Validate_StillFailsAHardViolationAsInvalidOutput(string output)
    {
        var exception = Assert.Throws<ScriptBrokenException>(() => PlaywrightScriptRunner.Validate(output, PlausibleSchema));

        Assert.Equal(ScriptFailure.InvalidOutput, exception.Failure);
    }

    [Fact]
    public void Validate_AcceptsOutputThatStillFillsTheExpectedFields() =>
        PlaywrightScriptRunner.Validate("""{"name":"Gadget","price":1.5}""", SchemaJson.Create<Product>(), ["$.name", "$.price"]);

    [Fact]
    public async Task RunAsync_RefusesABiDiBrowserThatIsNotCamoufoxWithAnActionableError()
    {
        await using var runner = new PlaywrightScriptRunner(new BiDiOnlySession());

        var exception = await Assert.ThrowsAsync<NotSupportedException>(() => runner.RunAsync(
            "return \"{}\";",
            new Uri("http://127.0.0.1/"),
            SchemaJson.Parse("""{ "type": "object" }"""),
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("Use CloakBrowser, Scrapling, Camoufox or an external Chromium", exception.Message, StringComparison.Ordinal);
    }

    private static readonly Uri Shop = new("https://shop.example/products/1");

    private static NavigationSnapshot Navigation(int status, string? title = null, string? text = null, params (string Name, string Value)[] headers) =>
        new(Shop, status, headers.ToDictionary(header => header.Name, header => header.Value, StringComparer.OrdinalIgnoreCase), title, text);

    private sealed class FixedDetector(string? reason) : IChallengeDetector
    {
        public string? Detect(NavigationSnapshot navigation) => reason;
    }

    [Fact]
    public void ThrowIfBlocked_ReportsAChallengePageServedWithA200AsThrottledAndPausesTheHost()
    {
        var limiter = new HostRateLimiter(new RateLimitOptions { Jitter = TimeSpan.Zero }, new FakeTimeProvider());

        var exception = Assert.Throws<ScriptBrokenException>(() =>
            PlaywrightScriptRunner.ThrowIfBlocked(Navigation(200, "Just a moment..."), new FixedDetector("a verification page"), limiter));

        Assert.Equal(ScriptFailure.Throttled, exception.Failure);
        Assert.Contains("a verification page", exception.Message, StringComparison.Ordinal);
        Assert.Contains(Shop.ToString(), exception.Message, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromSeconds(5), limiter.Cooldown(Shop));
        Assert.Equal(1, limiter.GetStatistics(Shop).Challenges);
    }

    [Fact]
    public void ThrowIfBlocked_LeavesAPageTheDetectorAcceptsAlone()
    {
        var limiter = new HostRateLimiter();

        PlaywrightScriptRunner.ThrowIfBlocked(Navigation(200, "Widget"), new FixedDetector(null), limiter);

        Assert.Equal(TimeSpan.Zero, limiter.Cooldown(Shop));
        Assert.Equal(0, limiter.GetStatistics(Shop).Challenges);
    }

    [Fact]
    public void ThrowIfBlocked_DoesNothingWithoutADetectorOrANavigation()
    {
        PlaywrightScriptRunner.ThrowIfBlocked(Navigation(200, "Just a moment..."), detector: null, new HostRateLimiter());
        PlaywrightScriptRunner.ThrowIfBlocked(navigation: null, new FixedDetector("never asked"), new HostRateLimiter());
    }

    [Fact]
    public void ThrowIfBlocked_ReportsAThrottleStatusWithoutCountingAChallengeOrAskingTheDetector()
    {
        var limiter = new HostRateLimiter();

        var exception = Assert.Throws<ScriptBrokenException>(() =>
            PlaywrightScriptRunner.ThrowIfBlocked(Navigation(429), new FixedDetector("never asked"), limiter));

        Assert.Equal(ScriptFailure.Throttled, exception.Failure);
        Assert.Contains("429", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, limiter.GetStatistics(Shop).Challenges);
    }

    [Fact]
    public void ThrowIfBlocked_PausesTheHostForAThrottleStatusWhenTheBrowserDoesNotReportItsResponses()
    {
        var limiter = new HostRateLimiter(new RateLimitOptions { Jitter = TimeSpan.Zero }, new FakeTimeProvider());

        Assert.Throws<ScriptBrokenException>(() => PlaywrightScriptRunner.ThrowIfBlocked(
            Navigation(429, null, null, ("retry-after", "30")), detector: null, limiter, recordThrottleStatus: true));

        Assert.Equal(TimeSpan.FromSeconds(30), limiter.Cooldown(Shop));
        Assert.Equal(1, limiter.GetStatistics(Shop).ThrottleResponses[429]);
    }

    [Fact]
    public void ThrowIfBlocked_DoesNotReportAThrottleStatusTheBrowserAlreadyReported()
    {
        var limiter = new HostRateLimiter(new RateLimitOptions { Jitter = TimeSpan.Zero }, new FakeTimeProvider());
        limiter.RecordResponse(Shop, 429);

        Assert.Throws<ScriptBrokenException>(() => PlaywrightScriptRunner.ThrowIfBlocked(Navigation(429), detector: null, limiter));

        Assert.Equal(1, limiter.GetStatistics(Shop).ThrottleResponses[429]);
    }

    [Fact]
    public void ThrowIfBlocked_StillReportsAChallengeWhenNoLimiterIsKnown()
    {
        var exception = Assert.Throws<ScriptBrokenException>(() =>
            PlaywrightScriptRunner.ThrowIfBlocked(Navigation(200), new FixedDetector("a block page"), limiter: null));

        Assert.Equal(ScriptFailure.Throttled, exception.Failure);
    }

    [Theory]
    [InlineData("Just a moment...", null)]
    [InlineData("Access Denied", null)]
    [InlineData("Pardon Our Interruption", null)]
    [InlineData(null, "Please verify you are a human to continue.")]
    [InlineData("Lenovo", "Toegang geweigerd")]
    public void TextChallengeDetector_RecognisesAChallengeInTheTitleOrAShortBody(string? title, string? text)
    {
        Assert.NotNull(TextChallengeDetector.Default.Detect(Navigation(200, title, text)));
    }

    [Fact]
    public void TextChallengeDetector_RecognisesAChallengeMitigationHeader()
    {
        Assert.NotNull(TextChallengeDetector.Default.Detect(Navigation(200, "Widget", "Welcome", ("CF-Mitigated", "challenge"))));
    }

    [Fact]
    public void TextChallengeDetector_IgnoresARealPageThatMerelyMentionsACaptchaInALongBody()
    {
        var body = "Widget " + new string('x', 5000) + " we use a captcha on the contact form";

        Assert.Null(TextChallengeDetector.Default.Detect(Navigation(200, "Widget", body)));
        Assert.Null(TextChallengeDetector.Default.Detect(Navigation(200, "Widget", null)));
    }

    private sealed class BiDiOnlySession : IBrowserSession
    {
        public BrowserProtocol Protocol => BrowserProtocol.WebDriverBiDi;

        public Uri Endpoint => new("ws://127.0.0.1:1/session");

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
