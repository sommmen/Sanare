using System.Text.Json;
using Microsoft.Extensions.AI;
using Sanare.Core.Agents;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Tests.Support;

namespace Sanare.Core.Tests.Unit.Scripting;

public class ExtractionScriptAuthorOfflineTests
{
    private static readonly Uri Url = new("http://127.0.0.1:1/product");

    // ReSharper disable once NotAccessedPositionalProperty.Local - read reflectively by SchemaJson
    private sealed record Product(string? Name);

    [Theory]
    [InlineData("""return System.IO.File.ReadAllText("secret.txt");""")]
    [InlineData("""return Environment.GetEnvironmentVariable("API_KEY");""")]
    [InlineData("""return System.Diagnostics.Process.Start("calc").ToString();""")]
    public async Task AuthorAsync_RejectsADraftThatLeavesTheScriptGuardAllowListAndLetsTheAgentGiveUp(string forbidden)
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, forbidden),
            ScriptedChatClient.Says("I could not write a script."));
        var author = Author(model);

        var exception = await Assert.ThrowsAsync<ScriptAuthoringException>(
            () => author.AuthorAsync(Url, SchemaJson.Create<Product>(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.StartsWith($"rejected ({ScriptFailure.Compilation})", exception.LastRejection, StringComparison.Ordinal);
        var toolResult = model.Calls[1].SelectMany(message => message.Contents).OfType<FunctionResultContent>().Single();
        Assert.Contains("Fix the script and submit again.", toolResult.Result?.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuthorAsync_ShowsTheModelARunDraftFailureAndRejectsABlankScript()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.RunToolName, "return Page.NoSuchMember();"),
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, "  "),
            ScriptedChatClient.Says("Giving up."));
        var author = Author(model);

        var exception = await Assert.ThrowsAsync<ScriptAuthoringException>(
            () => author.AuthorAsync(Url, SchemaJson.Create<Product>(), cancellationToken: TestContext.Current.CancellationToken));

        var results = model.Calls[2].SelectMany(message => message.Contents).OfType<FunctionResultContent>().Select(result => result.Result?.ToString()).ToList();
        Assert.Contains(results, result => result!.StartsWith($"failed ({ScriptFailure.Compilation})", StringComparison.Ordinal) && result.Contains("NoSuchMember", StringComparison.Ordinal));
        Assert.Equal("rejected: pass the script as the 'script' argument.", exception.LastRejection);
    }

    [Fact]
    public async Task AuthorAsync_GivesTheModelTheBrokenScriptAndTheFailureWhenRepairing()
    {
        var model = new ScriptedChatClient(ScriptedChatClient.Says("No change."));
        var author = Author(model);

        await Assert.ThrowsAsync<ScriptAuthoringException>(() => author.AuthorAsync(
            Url,
            SchemaJson.Create<Product>(),
            "NoData: the selectors no longer match",
            "return \"old-script\";",
            TestContext.Current.CancellationToken));

        var prompt = string.Concat(model.Calls[0].Where(message => message.Role == ChatRole.User).Select(message => message.Text));
        Assert.Contains("old-script", prompt, StringComparison.Ordinal);
        Assert.Contains("NoData: the selectors no longer match", prompt, StringComparison.Ordinal);
    }

    private const string ReadsInputs = """return JsonSerializer.Serialize(new Dictionary<string, object?> { ["name"] = Inputs.GetProperty("size").GetString() });""";

    [Fact]
    public async Task AuthorAsync_WithInputs_RejectsAScriptThatNeverReadsThem()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, """return "{\"name\":\"fixed\"}";"""),
            ScriptedChatClient.Says("Giving up."));
        var runner = new FakeRunner((_, _) => """{"name":"fixed"}""");

        var exception = await Assert.ThrowsAsync<ScriptAuthoringException>(() => Author(model, runner).AuthorAsync(
            Url, SchemaJson.Create<Product>(), null, null, null, TestContext.Current.CancellationToken, inputs: ScriptInputs.From(new { size = "S" })));

        Assert.Contains("never reads Inputs", exception.LastRejection, StringComparison.Ordinal);
        Assert.Empty(runner.Runs);
    }

    [Fact]
    public async Task AuthorAsync_WithFiles_RejectsAScriptThatNeverReadsFiles()
    {
        var inputs = new ScriptInputs(ScriptInputs.None.Values) { Files = { ["drawing"] = new ScriptFile("a.txt", "text/plain", [1]) } };
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, """return "{\"name\":\"fixed\"}";"""),
            ScriptedChatClient.Says("Giving up."));

        var exception = await Assert.ThrowsAsync<ScriptAuthoringException>(() => Author(model, new FakeRunner((_, _) => """{"name":"x"}""")).AuthorAsync(
            Url, SchemaJson.Create<Product>(), null, null, null, TestContext.Current.CancellationToken, inputs: inputs));

        Assert.Contains("never reads Files", exception.LastRejection, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuthorAsync_WithInputs_RunsASecondSampleAndRejectsAScriptWhoseDataDoesNotFollowTheInputs()
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""");
        var inputs = new ScriptInputs(
            SchemaJson.Parse("""{"size":"S"}"""),
            SchemaJson.Parse("""{"type":"object","properties":{"size":{"enum":["S","L"]}}}"""));
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, ReadsInputs + " // touches Inputs but returns the same"),
            ScriptedChatClient.Says("Giving up."));
        var runner = new FakeRunner((_, _) => """{"name":"constant"}""");

        var exception = await Assert.ThrowsAsync<ScriptAuthoringException>(() => Author(model, runner).AuthorAsync(
            Url, schema, null, null, null, TestContext.Current.CancellationToken, inputs: inputs));

        Assert.Equal(["S", "L"], runner.Runs.Select(run => run.GetProperty("size").GetString()));
        Assert.Contains("same data", exception.LastRejection, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuthorAsync_WithInputs_AcceptsAScriptWhoseDataFollowsTheInputsAndReturnsTheCallersSample()
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""");
        var inputs = new ScriptInputs(
            SchemaJson.Parse("""{"size":"S"}"""),
            SchemaJson.Parse("""{"type":"object","properties":{"size":{"enum":["S","L"]}}}"""));
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, ReadsInputs),
            ScriptedChatClient.Says("Done."));
        var runner = new FakeRunner((_, values) => $$"""{"name":"{{values.GetProperty("size").GetString()}}"}""");

        var authored = await Author(model, runner).AuthorAsync(
            Url, schema, null, null, null, TestContext.Current.CancellationToken, inputs: inputs);

        Assert.Equal("S", authored.SampleData.GetProperty("name").GetString());
        Assert.Equal(2, runner.Runs.Count);
    }

    [Fact]
    public async Task AuthorAsync_WithInputs_UsesTheAlternateInputsTheAgentSuppliesAsTheSecondSample()
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""");
        var inputs = ScriptInputs.From(new { size = "S" });
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, ReadsInputs, alternateInputs: new Dictionary<string, object?> { ["size"] = "XXL" }),
            ScriptedChatClient.Says("Done."));
        var runner = new FakeRunner((_, values) => $$"""{"name":"{{values.GetProperty("size").GetString()}}"}""");

        await Author(model, runner).AuthorAsync(Url, schema, null, null, null, TestContext.Current.CancellationToken, inputs: inputs);

        Assert.Equal(["S", "XXL"], runner.Runs.Select(run => run.GetProperty("size").GetString()));
    }

    [Fact]
    public async Task AuthorAsync_WithInputs_SkipsTheSecondSampleWhenNoOtherValueCanBeDerived()
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""");
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, ReadsInputs),
            ScriptedChatClient.Says("Done."));
        var runner = new FakeRunner((_, values) => $$"""{"name":"{{values.GetProperty("size").GetString()}}"}""");

        await Author(model, runner).AuthorAsync(Url, schema, null, null, null, TestContext.Current.CancellationToken, inputs: ScriptInputs.From(new { size = "S" }));

        Assert.Single(runner.Runs);
    }

    [Fact]
    public async Task AuthorAsync_WithInputs_TreatsAlternateInputsEqualToTheCallersValuesAsMissing()
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""");
        var inputs = new ScriptInputs(
            SchemaJson.Parse("""{"size":"S"}"""),
            SchemaJson.Parse("""{"type":"object","properties":{"size":{"enum":["S","L"]}}}"""));
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, ReadsInputs + " // returns constant data", alternateInputs: new Dictionary<string, object?> { ["size"] = "S" }),
            ScriptedChatClient.Says("Giving up."));
        var runner = new FakeRunner((_, _) => """{"name":"constant"}""");

        var exception = await Assert.ThrowsAsync<ScriptAuthoringException>(() => Author(model, runner).AuthorAsync(
            Url, schema, null, null, null, TestContext.Current.CancellationToken, inputs: inputs));

        Assert.Equal(["S", "L"], runner.Runs.Select(run => run.GetProperty("size").GetString()));
        Assert.Contains("same data", exception.LastRejection, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuthorAsync_WithAnExplicitExclusiveBound_DerivesASecondSampleInsideIt()
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""");
        var inputs = new ScriptInputs(
            SchemaJson.Parse("""{"qty":9}"""),
            SchemaJson.Parse("""{"type":"object","properties":{"qty":{"type":"integer","exclusiveMaximum":10}},"required":["qty"]}"""));
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, """return JsonSerializer.Serialize(new Dictionary<string, object?> { ["name"] = Inputs.GetProperty("qty").GetInt32().ToString() });"""),
            ScriptedChatClient.Says("Done."));
        var runner = new FakeRunner((_, values) => $$"""{"name":"{{values.GetProperty("qty").GetInt32()}}"}""");

        var authored = await Author(model, runner).AuthorAsync(Url, schema, null, null, null, TestContext.Current.CancellationToken, inputs: inputs);

        Assert.Equal("9", authored.SampleData.GetProperty("name").GetString());
        Assert.Equal([9, 8], runner.Runs.Select(run => run.GetProperty("qty").GetInt32()));
    }

    [Fact]
    public async Task AuthorAsync_WithInputs_IgnoresAnAlternateThatBreaksTheInputSchemaAndDerivesOne()
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""");
        var inputs = new ScriptInputs(
            SchemaJson.Parse("""{"qty":9}"""),
            SchemaJson.Parse("""{"type":"object","properties":{"qty":{"type":"integer","exclusiveMaximum":10}},"required":["qty"]}"""));
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(
                ExtractionScriptAuthor.SubmitToolName,
                """return JsonSerializer.Serialize(new Dictionary<string, object?> { ["name"] = Inputs.GetProperty("qty").GetInt32().ToString() });""",
                alternateInputs: new Dictionary<string, object?> { ["qty"] = 10 }),
            ScriptedChatClient.Says("Done."));
        var runner = new FakeRunner((_, values) => $$"""{"name":"{{values.GetProperty("qty").GetInt32()}}"}""");

        await Author(model, runner).AuthorAsync(Url, schema, null, null, null, TestContext.Current.CancellationToken, inputs: inputs);

        Assert.Equal([9, 8], runner.Runs.Select(run => run.GetProperty("qty").GetInt32()));
    }

    [Fact]
    public async Task AuthorAsync_RefusesAFourthLiveRun()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, "draft"),
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, "draft"),
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, "draft"),
            ScriptedChatClient.CallsTool(ExtractionScriptAuthor.SubmitToolName, "draft"),
            ScriptedChatClient.Says("Giving up."));
        var runner = new FakeRunner((_, _) => "{}");
        var schema = SchemaJson.Parse("""{"type":"object","required":["name"],"properties":{"name":{"type":"string"}}}""");

        var exception = await Assert.ThrowsAsync<ScriptAuthoringException>(() => Author(model, runner).AuthorAsync(Url, schema, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(3, runner.Runs.Count);
        Assert.Contains("live run budget used", exception.LastRejection, StringComparison.Ordinal);
    }

    private static ExtractionScriptAuthor Author(ScriptedChatClient model, IScriptRunner runner)
    {
        var browser = new ExternalBrowserSession(new Uri("http://127.0.0.1:1"));
        return new ExtractionScriptAuthor(new ChatClientAgentFactory(model), browser, runner);
    }

    private sealed class FakeRunner(Func<string, JsonElement, string> output) : IScriptRunner
    {
        public List<JsonElement> Runs { get; } = [];

        public Task<ScriptRun> RunScriptAsync(string script, Uri url, JsonElement schema, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Inputs must be passed with the inputs overload.");

        public Task<ScriptRun> RunScriptAsync(string script, Uri url, JsonElement schema, ScriptInputs? inputs, TimeSpan? timeout, CancellationToken cancellationToken)
        {
            inputs?.Validate();
            var values = inputs?.Values ?? ScriptInputs.None.Values;
            Runs.Add(values);
            return Task.FromResult(new ScriptRun(PlaywrightScriptRunner.Validate(output(script, values), schema), BrowserBackend.Scrapling));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static ExtractionScriptAuthor Author(ScriptedChatClient model)
    {
        var browser = new ExternalBrowserSession(new Uri("http://127.0.0.1:1"));
        return new ExtractionScriptAuthor(new ChatClientAgentFactory(model), browser, new PlaywrightScriptRunner(browser));
    }
}
