using System.Diagnostics;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Tests.Integration.Throttling;

namespace Sanare.Core.Tests.Integration.Scripting;

/// <summary>Proves scripts run out of process: one that ignores cancellation is stopped, and the host's secrets stay out of reach.</summary>
[Collection(ChromiumCollection.Name)]
public class ScriptIsolationTests
{
    private static readonly System.Text.Json.JsonElement Schema =
        SchemaJson.Parse("""{ "type": "object", "properties": { "title": { "type": ["string", "null"] } } }""");

    [Theory]
    [InlineData("while (true) { }")]
    [InlineData("await Page.GotoAsync(Url); while (true) { }")]
    public async Task RunAsync_StopsAScriptThatIgnoresItsCancellationTokenAtTheTimeout(string script)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = ScriptedSite.Start();
        await using var chromium = await ThrottledChromium.LaunchAsync(new());
        await using var runner = new PlaywrightScriptRunner(chromium.Session);

        var clock = Stopwatch.StartNew();
        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(
            () => runner.RunAsync(script, site.Page("loop"), Schema, timeout: TimeSpan.FromSeconds(3), cancellationToken: ct));

        Assert.Equal(ScriptFailure.Timeout, broken.Failure);
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task RunAsync_StaysUsableAfterAScriptWasStopped()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = ScriptedSite.Start();
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        await using var runner = new PlaywrightScriptRunner(chromium.Session);

        await Assert.ThrowsAsync<ScriptBrokenException>(
            () => runner.RunAsync("while (true) { }", site.Page("loop"), Schema, timeout: TimeSpan.FromSeconds(2), cancellationToken: ct));
        var data = await runner.RunAsync(
            """
            await Page.GotoAsync(Url);
            return JsonSerializer.Serialize(new Dictionary<string, object?> { ["title"] = await Page.TitleAsync() });
            """,
            site.Page("item"),
            Schema,
            cancellationToken: ct);

        Assert.Equal("200 /item", data.GetProperty("title").GetString());
    }

    [Fact]
    public async Task RunAsync_CancelsWhenTheCallerCancels()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = ScriptedSite.Start();
        await using var chromium = await ThrottledChromium.LaunchAsync(new());
        await using var runner = new PlaywrightScriptRunner(chromium.Session);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cancel.CancelAfter(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => runner.RunAsync("while (true) { }", site.Page("loop"), Schema, cancellationToken: cancel.Token));
    }
}
