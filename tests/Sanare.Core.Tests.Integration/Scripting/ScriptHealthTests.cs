using System.Globalization;
using Sanare.Core.Agents;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Tests.Integration.Throttling;
using Sanare.Core.Tests.Support;

namespace Sanare.Core.Tests.Integration.Scripting;

/// <summary>A template of pages whose battery markup changes on half the pages: the stored script keeps returning data, only less of it.</summary>
[Collection(ChromiumCollection.Name)]
public sealed class ScriptHealthTests : IDisposable
{
    private const string Capacity = "$.battery.capacityMah";
    private const int Pages = 12;
    private const string Template = "tablets";

    private const string TabletScript = """
        await Page.GotoAsync(Url);
        async Task<string?> Text(string selector) =>
            await Page.Locator(selector).CountAsync() == 0 ? null : (await Page.Locator(selector).First.InnerTextAsync()).Trim();
        var capacity = await Text(".battery");
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["name"] = await Text("h1"),
            ["battery"] = new Dictionary<string, object?>
            {
                ["capacityMah"] = capacity is null ? null : int.Parse(capacity.Replace(" mAh", ""), CultureInfo.InvariantCulture),
            },
        });
        """;

    private static readonly System.Text.Json.JsonElement Schema = SchemaJson.Parse("""
        {"type":"object","required":["name"],"properties":{
          "name":{"type":["string","null"]},
          "battery":{"type":"object","properties":{"capacityMah":{"type":["integer","null"],"minimum":1000}}}}}
        """);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"sanare-health-it-{Guid.NewGuid():N}");

    // Page 0 has no battery row, so the script's expected fields leave the capacity out and a later loss is silent.
    private static string Tablet(int number, bool batteryRowRenamed) => number == 0
        ? $"<h1>Tablet {number}</h1>"
        : $"<h1>Tablet {number}</h1><span class=\"{(batteryRowRenamed ? "power" : "battery")}\">{4000 + (number * 100)} mAh</span>";

    [Fact]
    public async Task ExtractBatchAsync_WhenTheBatteryMarkupChangesOnHalfThePages_ReportsDecayOnTheCapacity()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = StaticPageServer.Start(string.Empty);
        site.PageFor = path => Tablet(PageNumber(path), batteryRowRenamed: false);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var scripts = Path.Combine(_root, "scripts");
        var store = new ScriptStore(scripts);
        var health = new ScriptHealthStore(Path.Combine(_root, "health"), new() { WindowSize = Pages, MinSamples = 10 });
        var runner = new PlaywrightScriptRunner(chromium.Session);
        var model = new ScriptedChatClient(ScriptedChatClient.CallsTool(ProductScripts.SubmitTool, TabletScript), ScriptedChatClient.Says("Submitted."));
        var extractor = new ScriptedExtractor(new ExtractionScriptAuthor(new ChatClientAgentFactory(model), chromium.Session, runner), runner, store, health)
        {
            RepairBrokenScripts = false,
        };
        var urls = Enumerable.Range(0, Pages).Select(number => new Uri(site.Url, $"tablets/{number}")).ToList();

        var first = await extractor.ExtractBatchAsync(urls, Schema, Template, ct);

        Assert.All(first, result => Assert.True(result.Succeeded, result.Failure?.Message));
        Assert.Equal(ExtractionSource.Authored, first[0].Extraction!.Source);
        Assert.All(first.Skip(1), result => Assert.Equal(ExtractionSource.StoredScript, result.Extraction!.Source));
        Assert.Equal(ScriptHealthStatus.Healthy, first[^1].Extraction!.Health.Status);
        Assert.Equal(ScriptHealthStatus.Healthy, extractor.GetHealth(urls[0], Schema, Template).Status);

        var commits = store.History(urls[0], Schema, Template).Count;
        site.PageFor = path => Tablet(PageNumber(path), batteryRowRenamed: PageNumber(path) % 2 == 1);
        var second = await extractor.ExtractBatchAsync(urls, Schema, Template, ct);

        Assert.All(second, result => Assert.True(result.Succeeded, result.Failure?.Message));
        var decayed = second[^1].Extraction!.Health;
        Assert.Equal(ScriptHealthStatus.Decayed, decayed.Status);
        Assert.Contains(decayed.Reasons, reason => reason.StartsWith("battery.capacityMah fill ", StringComparison.Ordinal));
        Assert.Equal(ScriptHealthStatus.Decayed, extractor.GetHealth(urls[0], Schema, Template).Status);
        Assert.Equal(ScriptHealthStatus.Decayed, Assert.Single(decayed.Paths, path => path.Path == Capacity).Status);
        Assert.Equal(commits, store.History(urls[0], Schema, Template).Count);
        Assert.Empty(Directory.EnumerateFiles(scripts, "*.health.json", SearchOption.AllDirectories));
        Assert.Single(Directory.EnumerateFiles(Path.Combine(_root, "health"), "*.health.json"));
    }

    [Fact]
    public async Task ExtractBatchAsync_WhenTheHeaderSelectorReturnsTheSameTextOnEveryPage_ReportsTheNameAsConstant()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = StaticPageServer.Start(string.Empty);
        site.PageFor = path => Tablet(PageNumber(path), batteryRowRenamed: false);
        await using var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
        var store = new ScriptStore(Path.Combine(_root, "scripts"));
        var health = new ScriptHealthStore(Path.Combine(_root, "health"), new() { WindowSize = Pages, MinSamples = 10 });
        var runner = new PlaywrightScriptRunner(chromium.Session);
        var model = new ScriptedChatClient(ScriptedChatClient.CallsTool(ProductScripts.SubmitTool, TabletScript), ScriptedChatClient.Says("Submitted."));
        var extractor = new ScriptedExtractor(new ExtractionScriptAuthor(new ChatClientAgentFactory(model), chromium.Session, runner), runner, store, health)
        {
            RepairBrokenScripts = false,
        };
        var urls = Enumerable.Range(0, Pages).Select(number => new Uri(site.Url, $"tablets/{number}")).ToList();

        var first = await extractor.ExtractBatchAsync(urls, Schema, Template, ct);

        Assert.All(first, result => Assert.True(result.Succeeded, result.Failure?.Message));
        Assert.Equal(ScriptHealthStatus.Healthy, first[^1].Extraction!.Health.Status);

        site.PageFor = path => $"<h1>Tablet shop</h1><h2>Tablet {PageNumber(path)}</h2><span class=\"battery\">{4000 + (PageNumber(path) * 100)} mAh</span>";
        var second = await extractor.ExtractBatchAsync(urls, Schema, Template, ct);

        Assert.All(second, result => Assert.True(result.Succeeded, result.Failure?.Message));
        var decayed = second[^1].Extraction!.Health;
        Assert.Equal(ScriptHealthStatus.Decayed, decayed.Status);
        Assert.Equal([$"name constant across {Pages} pages"], decayed.Reasons);
        Assert.Equal(ScriptHealthStatus.Healthy, Assert.Single(decayed.Paths, path => path.Path == Capacity).Status);
    }
    private static int PageNumber(string path) => int.Parse(path[(path.LastIndexOf('/') + 1)..], CultureInfo.InvariantCulture);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            // Git marks object files read-only, which Directory.Delete refuses on Windows.
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
    }
}
