using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Sanare.Core.Scripting;
using Sanare.Core.Throttling;
using Sanare.ScriptHost;

namespace Sanare.Core.Tests.Unit.Scripting;

public class ScriptHttpBrokerTests
{
    private static readonly Uri Api = new("https://shop.example/api/products/1");

    private static HttpMessage Admit(Uri? url = null) => new(1, HttpMessage.Admit, (url ?? Api).AbsoluteUri);

    private static HttpMessage Report(int status, string? text = null, params (string Name, string Value)[] headers) =>
        new(2, HttpMessage.Report, Api.AbsoluteUri, status, headers.ToDictionary(h => h.Name, h => h.Value), text);

    private static HostRateLimiter Limiter(FakeTimeProvider? time = null) =>
        new(new RateLimitOptions { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero }, time ?? new FakeTimeProvider());

    [Fact]
    public async Task Admit_ClaimsATurnOnTheSharedLimiterSoTheCallIsCountedLikeAPageLoad()
    {
        var limiter = Limiter();
        var broker = new ScriptHttpBroker(limiter, null);

        Assert.Null(await broker.HandleAsync(Admit(), TestContext.Current.CancellationToken));
        Assert.Null(await broker.HandleAsync(Admit(), TestContext.Current.CancellationToken));

        Assert.Equal(2, limiter.GetStatistics(Api).Requests);
    }

    [Fact]
    public async Task Admit_QueuesBehindTheHostsPacingLikeAPageLoad()
    {
        var limiter = new HostRateLimiter(new RateLimitOptions { MinDelay = TimeSpan.FromSeconds(2), Jitter = TimeSpan.Zero }, new FakeTimeProvider());
        limiter.TryReserve(Api, TimeSpan.MaxValue, out _);
        var broker = new ScriptHttpBroker(limiter, null);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        // The wait itself is not run on the fake clock, so an already cancelled token skips it and only the reservation is checked.
        Assert.Null(await broker.HandleAsync(Admit(), cancelled.Token));

        Assert.True(limiter.TryReserve(Api, TimeSpan.MaxValue, out var wait));
        Assert.Equal(TimeSpan.FromSeconds(4), wait);
    }

    [Fact]
    public async Task Admit_RefusesWhileTheHostIsPausedLongerThanTheHoldAndDoesNotCountARequest()
    {
        var limiter = Limiter();
        limiter.RecordResponse(Api, 429, "120");
        var broker = new ScriptHttpBroker(limiter, null);

        var refused = await broker.HandleAsync(Admit(), TestContext.Current.CancellationToken);

        Assert.Contains("paused", refused, StringComparison.Ordinal);
        Assert.Equal(0, limiter.GetStatistics(Api).Requests);
        Assert.Equal(refused, broker.Blocked);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(403)]
    [InlineData(503)]
    public async Task Report_PausesTheHostForAThrottleStatusAndBlocksTheRun(int status)
    {
        var limiter = Limiter();
        var broker = new ScriptHttpBroker(limiter, null);

        var blocked = await broker.HandleAsync(Report(status, "{}", ("Retry-After", "30")), TestContext.Current.CancellationToken);

        Assert.Contains(status.ToString(System.Globalization.CultureInfo.InvariantCulture), blocked, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromSeconds(30), limiter.Cooldown(Api));
        Assert.Equal(1, limiter.GetStatistics(Api).ThrottleResponses[status]);
        Assert.NotNull(broker.Blocked);
    }

    [Fact]
    public async Task Report_TreatsAChallengeBodyServedWithA200AsAPauseAndABlock()
    {
        var limiter = Limiter();
        var broker = new ScriptHttpBroker(limiter, TextChallengeDetector.Default);

        var blocked = await broker.HandleAsync(Report(200, "Just a moment... verify you are a human"), TestContext.Current.CancellationToken);

        Assert.Contains("challenge", blocked, StringComparison.Ordinal);
        Assert.Equal(Api, broker.ChallengeUrl);
        Assert.Equal(1, limiter.GetStatistics(Api).Challenges);
        Assert.Equal(TimeSpan.FromSeconds(5), limiter.Cooldown(Api));
    }

    [Fact]
    public async Task Report_LetsAJsonAnswerThroughAndResetsTheBackoff()
    {
        var limiter = Limiter();
        var broker = new ScriptHttpBroker(limiter, TextChallengeDetector.Default);

        Assert.Null(await broker.HandleAsync(Report(200, """{"name":"Widget"}"""), TestContext.Current.CancellationToken));

        Assert.Null(broker.Blocked);
        Assert.Equal(TimeSpan.Zero, limiter.Cooldown(Api));
    }

    [Fact]
    public async Task Report_StillStopsOnAThrottleStatusWithoutALimiter()
    {
        var broker = new ScriptHttpBroker(null, null);

        Assert.Null(await broker.HandleAsync(Admit(), TestContext.Current.CancellationToken));
        Assert.NotNull(await broker.HandleAsync(Report(429), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://shop.example/x")]
    [InlineData("/relative")]
    public async Task Handle_RefusesAnythingButHttpAndHttps(string url)
    {
        var broker = new ScriptHttpBroker(Limiter(), null);

        Assert.NotNull(await broker.HandleAsync(Admit() with { Url = url }, TestContext.Current.CancellationToken));
    }
}

public class ScriptHttpTests
{
    private sealed class FakeGate(Func<Uri, string?>? admit = null, Func<int, string?>? report = null) : IHttpGate
    {
        public List<string> Calls { get; } = [];

        public Task<string?> AdmitAsync(Uri url, CancellationToken cancellationToken)
        {
            Calls.Add($"admit {url}");
            return Task.FromResult(admit?.Invoke(url));
        }

        public Task<string?> ReportAsync(Uri url, int status, IReadOnlyDictionary<string, string> headers, string text, CancellationToken cancellationToken)
        {
            Calls.Add($"report {url} {status}");
            return Task.FromResult(report?.Invoke(status));
        }
    }

    private static HttpFetch Json(string body, int status = 200, params (string Name, string Value)[] headers) =>
        new(status, headers.ToDictionary(h => h.Name, h => h.Value, StringComparer.OrdinalIgnoreCase), System.Text.Encoding.UTF8.GetBytes(body));

    private static ScriptHttp Http(IHttpGate gate, Func<Uri, HttpFetch> fetch) =>
        new((url, _) => Task.FromResult(fetch(url)), gate, TestContext.Current.CancellationToken);

    [Fact]
    public async Task GetJsonAsync_AdmitsTheRequestThenReportsTheResponseAndReturnsTheParsedBody()
    {
        var gate = new FakeGate();
        var http = Http(gate, _ => Json("""{"price":9.5}"""));

        var result = await http.GetJsonAsync("https://shop.example/api");

        Assert.Equal(200, result.Status);
        Assert.Equal(9.5m, result.Body.GetProperty("price").GetDecimal());
        Assert.Equal(["admit https://shop.example/api", "report https://shop.example/api 200"], gate.Calls);
    }

    [Fact]
    public async Task GetJsonAsync_PacesEveryRedirectHopOnItsOwnHost()
    {
        var gate = new FakeGate();
        var http = Http(gate, url => url.Host == "shop.example"
            ? Json("", 302, ("Location", "https://cdn.example/data.json"))
            : Json("[1]"));

        var result = await http.GetJsonAsync("https://shop.example/api");

        Assert.Equal(1, result.Body[0].GetInt32());
        Assert.Equal(
            ["admit https://shop.example/api", "report https://shop.example/api 302", "admit https://cdn.example/data.json", "report https://cdn.example/data.json 200"],
            gate.Calls);
    }

    [Fact]
    public async Task GetJsonAsync_RefusesARedirectToAnotherScheme()
    {
        var http = Http(new FakeGate(), _ => Json("", 302, ("Location", "file:///etc/passwd")));

        await Assert.ThrowsAsync<ArgumentException>(() => http.GetJsonAsync("https://shop.example/api"));
    }

    [Fact]
    public async Task GetJsonAsync_StopsAfterTooManyRedirects()
    {
        var http = Http(new FakeGate(), _ => Json("", 302, ("Location", "https://shop.example/again")));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => http.GetJsonAsync("https://shop.example/api"));

        Assert.Contains("redirects", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ftp://shop.example/x")]
    [InlineData("file:///etc/passwd")]
    [InlineData("/relative")]
    [InlineData("javascript:alert(1)")]
    public async Task GetJsonAsync_AcceptsOnlyAbsoluteHttpUrls(string url)
    {
        var gate = new FakeGate();
        var http = Http(gate, _ => Json("{}"));

        await Assert.ThrowsAsync<ArgumentException>(() => http.GetJsonAsync(url));

        Assert.Empty(gate.Calls);
    }

    [Fact]
    public async Task GetJsonAsync_RefusesABodyOverTheCap()
    {
        var http = Http(new FakeGate(), _ => new HttpFetch(200, new Dictionary<string, string>(), new byte[ScriptHttp.MaxBodyBytes + 1]));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => http.GetJsonAsync("https://shop.example/api"));

        Assert.Contains("larger", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetJsonAsync_FailsOnASuccessfulAnswerThatIsNotJson()
    {
        var http = Http(new FakeGate(), _ => Json("<html>hi</html>"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => http.GetJsonAsync("https://shop.example/api"));
    }

    [Fact]
    public async Task GetJsonAsync_ReturnsAnErrorStatusWithoutABodyInsteadOfThrowing()
    {
        var http = Http(new FakeGate(), _ => Json("not found", 404));

        var result = await http.GetJsonAsync("https://shop.example/api");

        Assert.Equal(404, result.Status);
        Assert.Equal(JsonValueKind.Undefined, result.Body.ValueKind);
    }

    [Fact]
    public async Task GetJsonAsync_ThrowsWhenTheGateBlocksBeforeOrAfterTheRequest()
    {
        var sent = 0;
        var refusing = Http(new FakeGate(admit: _ => "paused"), _ => { sent++; return Json("{}"); });
        var blocking = Http(new FakeGate(report: _ => "challenge"), _ => Json("{}"));

        var before = await Assert.ThrowsAsync<InvalidOperationException>(() => refusing.GetJsonAsync("https://shop.example/api"));
        var after = await Assert.ThrowsAsync<InvalidOperationException>(() => blocking.GetJsonAsync("https://shop.example/api"));

        Assert.Equal("paused", before.Message);
        Assert.Equal(0, sent);
        Assert.Equal("challenge", after.Message);
    }
}

public class StdioHttpGateTests
{
    [Fact]
    public async Task AdmitAsync_WritesAMarkedLineAndReturnsTheApplicationsAnswer()
    {
        var ct = TestContext.Current.CancellationToken;
        var output = new SignalingWriter();
        using var replies = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.Out);
        using var input = new StreamReader(new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.In, replies.ClientSafePipeHandle));
        await using var writer = new StreamWriter(replies) { AutoFlush = true };
        var gate = new StdioHttpGate(input, output);

        var pending = gate.AdmitAsync(new Uri("https://shop.example/api"), ct);
        var line = (await output.Line.WaitAsync(ct)).Trim();
        Assert.StartsWith(ScriptProtocol.HttpMarker, line, StringComparison.Ordinal);
        var message = JsonSerializer.Deserialize<HttpMessage>(line[ScriptProtocol.HttpMarker.Length..])!;
        Assert.Equal(HttpMessage.Admit, message.Kind);
        Assert.Equal("https://shop.example/api", message.Url);

        await writer.WriteLineAsync(JsonSerializer.Serialize(new HttpReply(message.Id, "paused")));

        Assert.Equal("paused", await pending);
    }

    [Fact]
    public async Task AdmitAsync_FailsWhenTheApplicationClosesItsEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        using var replies = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.Out);
        using var input = new StreamReader(new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.In, replies.ClientSafePipeHandle));
        var gate = new StdioHttpGate(input, new StringWriter());

        var pending = gate.AdmitAsync(new Uri("https://shop.example/api"), ct);
        await replies.DisposeAsync();

        await Assert.ThrowsAsync<IOException>(() => pending);
    }

    private sealed class SignalingWriter : TextWriter
    {
        private readonly TaskCompletionSource<string> _line = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

        public Task<string> Line => _line.Task;

        public override Task WriteLineAsync(string? value)
        {
            _line.TrySetResult(value ?? string.Empty);
            return Task.CompletedTask;
        }
    }
}
