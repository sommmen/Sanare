using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Sanare.Core.Agents;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Tests.Support;

namespace Sanare.Core.Tests.Unit.Scripting;

public sealed class ReportRejectedTests : IDisposable
{
    private const string Template = "shop.example/products/**";
    private const string Script = """return "{\"name\":\"Widget\"}";""";
    private const string FixedScript = """return "{\"name\":\"Widget\",\"price\":3.9}";""";

    private static readonly JsonElement Schema = SchemaJson.Parse("""{"type":"object","required":["name"],"properties":{"name":{"type":"string"},"price":{"type":["number","null"]}}}""");
    private static readonly Uri First = new("https://shop.example/products/1");
    private static readonly Uri Second = new("https://shop.example/products/2");

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"sanare-rejected-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task ReportRejected_MarksTheScriptDecayedAndUnverifiesThePageAndTheNextExtractionRepairsItWithTheReason()
    {
        var ct = TestContext.Current.CancellationToken;
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, Script),
            ScriptedChatClient.Says("Submitted."),
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, FixedScript),
            ScriptedChatClient.Says("Fixed."));
        var (extractor, store) = Create(model, new ScriptRepairPolicy());
        await extractor.ExtractAsync(First, Schema, Template, ct);
        var second = await extractor.ExtractAsync(Second, Schema, Template, ct);
        Assert.Equal(ExtractionSource.StoredScript, second.Source);
        Assert.Equal([First.AbsoluteUri, Second.AbsoluteUri], store.Find(First, Schema, Template)!.VerifiedUrls);

        Assert.True(extractor.ReportRejected(Second, Schema, Template, "rate 39 is out of bounds"));

        var health = extractor.GetHealth(First, Schema, Template);
        Assert.Equal(ScriptHealthStatus.Decayed, health.Status);
        Assert.Contains("rejected by consumer: rate 39 is out of bounds", health.Reasons);
        Assert.Equal([First.AbsoluteUri], store.Find(First, Schema, Template)!.VerifiedUrls);

        var repaired = await extractor.ExtractAsync(Second, Schema, Template, ct);

        Assert.Equal(ExtractionSource.Repaired, repaired.Source);
        Assert.Equal(ScriptFailure.Rejected, repaired.Breakage?.Failure);
        Assert.Equal(3.9, repaired.Data.GetProperty("price").GetDouble());
        Assert.Equal(ScriptHealthStatus.Healthy, repaired.Health.Status);
        Assert.Equal(ScriptHealthStatus.Healthy, extractor.GetHealth(First, Schema, Template).Status);
        var prompt = string.Concat(model.Calls[2].Where(message => message.Role == ChatRole.User).Select(message => message.Text));
        Assert.Contains("rejected by consumer: rate 39 is out of bounds", prompt, StringComparison.Ordinal);
        Assert.Contains(Script, prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void ReportRejected_WhenNoScriptIsStored_ReturnsFalseAndChangesNothing()
    {
        var model = new ScriptedChatClient();
        var (extractor, store) = Create(model, new ScriptRepairPolicy());

        Assert.False(extractor.ReportRejected(First, Schema, Template, "empty"));

        Assert.Equal(ScriptHealthStatus.Healthy, extractor.GetHealth(First, Schema, Template).Status);
        Assert.Empty(store.List());
        Assert.Empty(model.Calls);
    }

    [Fact]
    public async Task ReportRejected_WhenTheRewriteBudgetIsSpent_KeepsRunningTheStoredScriptAndItsHealthStaysDecayed()
    {
        var ct = TestContext.Current.CancellationToken;
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, Script),
            ScriptedChatClient.Says("Submitted."));
        var (extractor, _) = Create(model, new ScriptRepairPolicy { MaxRewrites = 0 });
        await extractor.ExtractAsync(First, Schema, Template, ct);

        Assert.True(extractor.ReportRejected(First, Schema, Template, "empty"));
        Assert.True(extractor.ReportRejected(First, Schema, Template, "duplicate"));
        var firstSince = extractor.GetHealth(First, Schema, Template).DecayedSince;

        var again = await extractor.ExtractAsync(First, Schema, Template, ct);

        Assert.Equal(ExtractionSource.StoredScript, again.Source);
        Assert.Equal(ScriptHealthStatus.Decayed, again.Health.Status);
        Assert.Equal("rejected by consumer: duplicate", again.Health.Reasons[0]);
        Assert.Equal(firstSince, again.Health.DecayedSince);
        Assert.Equal(2, model.Calls.Count);
    }

    [Fact]
    public async Task ReportRejected_HonoursRepairDelayAndTheShouldRepairVeto()
    {
        var ct = TestContext.Current.CancellationToken;
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, Script),
            ScriptedChatClient.Says("Submitted."),
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, FixedScript),
            ScriptedChatClient.Says("Fixed."));
        var allow = new System.Runtime.CompilerServices.StrongBox<bool>(false);
        var seen = new List<string?>();
        var policy = new ScriptRepairPolicy
        {
            RepairDelay = TimeSpan.FromHours(1),
            ShouldRepair = health => { seen.Add(health.RejectedReason); return allow.Value; },
        };
        var (extractor, _) = Create(model, policy);
        await extractor.ExtractAsync(First, Schema, Template, ct);
        extractor.ReportRejected(First, Schema, Template, "empty");

        Assert.Equal(ExtractionSource.StoredScript, (await extractor.ExtractAsync(First, Schema, Template, ct)).Source);
        _time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(ExtractionSource.StoredScript, (await extractor.ExtractAsync(First, Schema, Template, ct)).Source);
        allow.Value = true;
        var repaired = await extractor.ExtractAsync(First, Schema, Template, ct);

        Assert.Equal(ExtractionSource.Repaired, repaired.Source);
        Assert.Equal(["empty", "empty"], seen);
    }

    [Fact]
    public void ReportRejected_RequiresAReason()
    {
        var (extractor, _) = Create(new ScriptedChatClient(), new ScriptRepairPolicy());

        Assert.Throws<ArgumentException>(() => extractor.ReportRejected(First, Schema, Template, " "));
    }

    private (ScriptedExtractor Extractor, ScriptStore Store) Create(ScriptedChatClient model, ScriptRepairPolicy policy)
    {
        var store = new ScriptStore(Path.Combine(_root, "scripts"), timeProvider: _time);
        var health = new ScriptHealthStore(Path.Combine(_root, "health"), timeProvider: _time);
        var runner = new OutputRunner();
        var author = new ExtractionScriptAuthor(new ChatClientAgentFactory(model), new ExternalBrowserSession(new Uri("http://127.0.0.1:1")), runner);
        return (new ScriptedExtractor(author, runner, store, health) { RepairPolicy = policy }, store);
    }

    private sealed class OutputRunner : IScriptRunner
    {
        public Task<ScriptRun> RunScriptAsync(string script, Uri url, JsonElement schema, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ScriptRun(PlaywrightScriptRunner.Validate(script.Contains("price", StringComparison.Ordinal) ? """{"name":"Widget","price":3.9}""" : """{"name":"Widget"}""", schema), BrowserBackend.Scrapling));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
