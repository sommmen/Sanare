using System.Text;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Sample;

namespace Sanare.Core.Tests.Integration.Scripting;

/// <summary>A caller-provided file reaches a file input by name, from memory, with no host path involved.</summary>
[Collection(CloakBrowserCollection.Name)]
public class ScriptFileInputTests
{
    private static ScriptInputs InputsWith(byte[] content, string fileName = "part.txt")
    {
        var inputs = ScriptInputs.None;
        inputs = new ScriptInputs(inputs.Values) { Files = { ["drawing"] = new ScriptFile(fileName, "text/plain", content) } };
        return inputs;
    }

    [Fact]
    public async Task RunScriptAsync_AttachesTheFileByNameSoThePageSeesItsNameSizeAndContentAndOnlyAFakePath()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        await using var site = StaticPageServer.Start(ConfiguratorPage.Html);
        await using var browser = await TestBrowser.LaunchAsync(ct);
        await using var runner = new PlaywrightScriptRunner(browser);

        var run = await runner.RunScriptAsync(
            ConfiguratorScripts.AttachDrawing,
            site.Url,
            SchemaJson.Parse(ConfiguratorScripts.FileSchema),
            InputsWith(Encoding.UTF8.GetBytes("abc\nsecond line")),
            null,
            ct);

        Assert.Equal("part.txt", run.Data.GetProperty("name").GetString());
        Assert.Equal("15", run.Data.GetProperty("size").GetString());
        Assert.Equal("abc", run.Data.GetProperty("line").GetString());
        Assert.Equal("C:\\fakepath\\part.txt", run.Data.GetProperty("value").GetString());
    }

    [Fact]
    public async Task RunScriptAsync_RejectsAnOversizedFileBeforeAnyProcessStarts()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = new Sanare.Core.Browser.ExternalBrowserSession(new Uri("http://127.0.0.1:1"));
        await using var runner = new PlaywrightScriptRunner(browser);

        var exception = await Assert.ThrowsAsync<ScriptInputException>(() => runner.RunScriptAsync(
            ConfiguratorScripts.AttachDrawing,
            new Uri("http://127.0.0.1:1/"),
            SchemaJson.Parse(ConfiguratorScripts.FileSchema),
            InputsWith(new byte[ScriptInputs.MaxFileBytes + 1], "part.pdf"),
            null,
            ct));

        Assert.Contains("limited to 5 MB", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunScriptAsync_RefusesSetInputFilesWrittenInTheScript()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var browser = new Sanare.Core.Browser.ExternalBrowserSession(new Uri("http://127.0.0.1:1"));
        await using var runner = new PlaywrightScriptRunner(browser);

        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(() => runner.RunScriptAsync(
            ConfiguratorScripts.SetInputFilesInScript,
            new Uri("http://127.0.0.1:1/"),
            SchemaJson.Parse(ConfiguratorScripts.FileSchema),
            InputsWith([1]),
            null,
            ct));

        Assert.Equal(ScriptFailure.Compilation, broken.Failure);
        Assert.Contains("SetInputFilesAsync", broken.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunScriptAsync_FailsAScriptThatAttachesAFileTheCallerDidNotProvide()
    {
        var ct = TestContext.Current.CancellationToken;
        await TestBrowser.SkipUnlessAvailableAsync(ct);
        await using var site = StaticPageServer.Start(ConfiguratorPage.Html);
        await using var browser = await TestBrowser.LaunchAsync(ct);
        await using var runner = new PlaywrightScriptRunner(browser);

        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(() => runner.RunScriptAsync(
            ConfiguratorScripts.AttachDrawing.Replace("\"drawing\"", "\"logo\"", StringComparison.Ordinal),
            site.Url,
            SchemaJson.Parse(ConfiguratorScripts.FileSchema),
            InputsWith([1]),
            null,
            ct));

        Assert.Equal(ScriptFailure.Runtime, broken.Failure);
        Assert.Contains("No file input named 'logo'; available: drawing", broken.Message, StringComparison.Ordinal);
    }
}
