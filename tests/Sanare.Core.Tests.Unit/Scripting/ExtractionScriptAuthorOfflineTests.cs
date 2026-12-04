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

    private static ExtractionScriptAuthor Author(ScriptedChatClient model)
    {
        var browser = new ExternalBrowserSession(new Uri("http://127.0.0.1:1"));
        return new ExtractionScriptAuthor(new ChatClientAgentFactory(model), browser, new PlaywrightScriptRunner(browser));
    }
}
