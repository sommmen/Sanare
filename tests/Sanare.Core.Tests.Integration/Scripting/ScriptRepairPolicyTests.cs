using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Sanare.Core.Agents;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Tests.Integration.Throttling;
using Sanare.Core.Tests.Support;

namespace Sanare.Core.Tests.Integration.Scripting;

/// <summary>When a stored script is rewritten: at once for a hard break, and for a decayed one only as <see cref="ScriptRepairPolicy"/> allows.</summary>
[Collection(ChromiumCollection.Name)]
public sealed class ScriptRepairPolicyTests : IDisposable
{
    private const string Template = "tablets";
    private const int Pages = 10;
    private const string Submit = ProductScripts.SubmitTool;

    private const string Header = """
        await Page.GotoAsync(Url);
        async Task<string?> Text(string selector) =>
            await Page.Locator(selector).CountAsync() == 0 ? null : (await Page.Locator(selector).First.InnerTextAsync()).Trim();
        async Task<int?> Mah(string selector) =>
            await Text(selector) is { } text ? int.Parse(text.Replace(" mAh", ""), CultureInfo.InvariantCulture) : null;
        """;

    private const string ReadsBattery = Header + """

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["name"] = await Text("h1"),
            ["battery"] = new Dictionary<string, object?> { ["capacityMah"] = await Mah(".battery") },
        });
        """;

    private const string ReadsOnlyPower = Header + """

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["name"] = await Text("h1"),
            ["battery"] = new Dictionary<string, object?> { ["capacityMah"] = await Mah(".power") },
        });
        """;

    private const string ReadsBatteryOrPower = Header + """

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["name"] = await Text("h1"),
            ["battery"] = new Dictionary<string, object?> { ["capacityMah"] = await Mah(".battery") ?? await Mah(".power") },
        });
        """;

    private const string ReadsHeading2 = Header + """

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["name"] = await Text("h2"),
            ["battery"] = new Dictionary<string, object?> { ["capacityMah"] = await Mah(".battery") },
        });
        """;

    private static readonly JsonElement Schema = SchemaJson.Parse("""
        {"type":"object","required":["name"],"properties":{
          "name":{"type":["string","null"]},
          "battery":{"type":"object","properties":{"capacityMah":{"type":["integer","null"],"minimum":1000}}}}}
        """);

    private static readonly ExtractionHealthOptions HealthOptions = new() { WindowSize = Pages, MinSamples = Pages };

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"sanare-repair-it-{Guid.NewGuid():N}");

    [Fact]
    public async Task ExtractAsync_WhenTheBatteryDecaysOnHalfThePages_WaitsForRepairDelayThenRepairsWithTheHealthReasonAndAReferencePage()
    {
        var ct = TestContext.Current.CancellationToken;
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(Submit, ReadsBattery),
            ScriptedChatClient.Says("Submitted."),
            ScriptedChatClient.CallsTool(Submit, ReadsOnlyPower),
            ScriptedChatClient.CallsTool(Submit, ReadsBatteryOrPower),
            ScriptedChatClient.Says("Fixed."));
        await using var rig = await Rig.StartAsync(_root, model, new() { RepairDelay = TimeSpan.FromDays(1) });
        await rig.AuthorAsync(ct);
        rig.RenameBatteryOnOddPages();

        var decayed = await rig.ExtractAsync(Enumerable.Range(0, 6), ct);

        Assert.All(decayed, result => Assert.Equal(ExtractionSource.StoredScript, result.Source));
        Assert.Equal(ScriptHealthStatus.Decayed, decayed[^1].Health.Status);
        Assert.Equal(2, model.Calls.Count);

        rig.Time.Advance(TimeSpan.FromHours(23));
        var early = await rig.ExtractAsync(6, ct);
        Assert.Equal(ExtractionSource.StoredScript, early.Source);
        Assert.Equal(2, model.Calls.Count);
        Assert.Equal(0, rig.Rewrites());

        rig.Time.Advance(TimeSpan.FromHours(2));
        var repaired = await rig.ExtractAsync(7, ct);

        Assert.Equal(ExtractionSource.Repaired, repaired.Source);
        Assert.Equal(ScriptFailure.Decayed, repaired.Breakage?.Failure);
        Assert.Equal(4700, repaired.Data.GetProperty("battery").GetProperty("capacityMah").GetInt32());
        Assert.Equal(1, rig.Rewrites());
        var prompt = string.Concat(model.Calls[2].Where(message => message.Role == ChatRole.User).Select(message => message.Text));
        Assert.Contains("battery.capacityMah fill", prompt, StringComparison.Ordinal);
        Assert.Contains(rig.Url(6).AbsoluteUri, prompt, StringComparison.Ordinal);
        var rejection = model.Calls[3].SelectMany(message => message.Contents).OfType<FunctionResultContent>().Single();
        Assert.StartsWith("rejected:", rejection.Result?.ToString(), StringComparison.Ordinal);
        Assert.Contains("$.battery.capacityMah", rejection.Result?.ToString(), StringComparison.Ordinal);
        Assert.Contains(rig.Url(6).AbsoluteUri, rejection.Result?.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExtractAsync_WhenDecayRepairIsSwitchedOffOrVetoed_ReturnsTheDataAndLeavesTheScriptAlone(bool veto)
    {
        var ct = TestContext.Current.CancellationToken;
        var model = new ScriptedChatClient(ScriptedChatClient.CallsTool(Submit, ReadsBattery), ScriptedChatClient.Says("Submitted."));
        var asked = new List<ScriptHealth>();
        var policy = veto
            ? new ScriptRepairPolicy { ShouldRepair = health => { asked.Add(health); return false; } }
            : new ScriptRepairPolicy { RepairOnDecay = false };
        await using var rig = await Rig.StartAsync(_root, model, policy);
        await rig.AuthorAsync(ct);
        rig.RenameBatteryOnOddPages();

        var results = await rig.ExtractAsync(Enumerable.Range(0, 8), ct);

        Assert.All(results, result => Assert.Equal(ExtractionSource.StoredScript, result.Source));
        Assert.Equal(ScriptHealthStatus.Decayed, results[^1].Health.Status);
        Assert.Equal(2, model.Calls.Count);
        Assert.Equal(0, rig.Rewrites());
        Assert.Equal(veto, asked.Count > 0);
        Assert.All(asked, health => Assert.Equal(ScriptHealthStatus.Decayed, health.Status));
    }

    [Fact]
    public async Task ExtractAsync_SharesOneRewriteBudgetBetweenDecayRepairsAndHardBreaks()
    {
        var ct = TestContext.Current.CancellationToken;
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(Submit, ReadsBattery),
            ScriptedChatClient.Says("Submitted."),
            ScriptedChatClient.CallsTool(Submit, ReadsBatteryOrPower),
            ScriptedChatClient.Says("Fixed."));
        await using var rig = await Rig.StartAsync(_root, model, new() { MaxRewrites = 1 });
        await rig.AuthorAsync(ct);
        rig.RenameBatteryOnOddPages();

        var results = await rig.ExtractAsync(Enumerable.Range(0, 6), ct);

        Assert.Equal(ExtractionSource.Repaired, results[^1].Source);
        Assert.Equal(4, model.Calls.Count);

        rig.Page = _ => "<h2>Gone</h2>";
        var thrown = await Assert.ThrowsAsync<ScriptBrokenException>(() => rig.ExtractAsync(6, ct));

        Assert.Equal(ScriptFailure.RequiredFieldEmpty, thrown.Failure);
        Assert.Equal(4, model.Calls.Count);
    }

    [Fact]
    public async Task ExtractAsync_WhenADecayRepairIsSpentByTheBudget_DoesNotCallTheModel()
    {
        var ct = TestContext.Current.CancellationToken;
        var model = new ScriptedChatClient(ScriptedChatClient.CallsTool(Submit, ReadsBattery), ScriptedChatClient.Says("Submitted."));
        await using var rig = await Rig.StartAsync(_root, model, new() { MaxRewrites = 0 });
        await rig.AuthorAsync(ct);
        rig.RenameBatteryOnOddPages();

        var results = await rig.ExtractAsync(Enumerable.Range(0, 8), ct);

        Assert.All(results, result => Assert.Equal(ExtractionSource.StoredScript, result.Source));
        Assert.Equal(ScriptHealthStatus.Decayed, results[^1].Health.Status);
        Assert.Equal(2, model.Calls.Count);
    }

    [Fact]
    public async Task ExtractAsync_RepairsAnEmptyRequiredFieldAtOnceWhateverTheDecayPolicySays()
    {
        var ct = TestContext.Current.CancellationToken;
        var model = new ScriptedChatClient(
            ScriptedChatClient.CallsTool(Submit, ReadsBattery),
            ScriptedChatClient.Says("Submitted."),
            ScriptedChatClient.CallsTool(Submit, ReadsHeading2),
            ScriptedChatClient.Says("Fixed."));
        var policy = new ScriptRepairPolicy { RepairOnDecay = false, RepairDelay = TimeSpan.FromDays(60), ShouldRepair = _ => false };
        await using var rig = await Rig.StartAsync(_root, model, policy);
        await rig.AuthorAsync(ct);
        rig.Page = number => $"<h2>Tablet {number}</h2><span class=\"battery\">{4000 + (number * 100)} mAh</span>";

        var repaired = await rig.ExtractAsync(1, ct);

        Assert.Equal(ExtractionSource.Repaired, repaired.Source);
        Assert.Equal(ScriptFailure.RequiredFieldEmpty, repaired.Breakage?.Failure);
        Assert.Equal("Tablet 1", repaired.Data.GetProperty("name").GetString());
    }

    [Fact]
    public async Task ExtractAsync_WhenAnOptionalFieldIsEmptyOnAPage_ReturnsTheDataWithoutRewriting()
    {
        var ct = TestContext.Current.CancellationToken;
        var model = new ScriptedChatClient(ScriptedChatClient.CallsTool(Submit, ReadsBattery), ScriptedChatClient.Says("Submitted."));
        await using var rig = await Rig.StartAsync(_root, model, new());
        await rig.AuthorAsync(ct);
        rig.Page = number => $"<h1>Tablet {number}</h1>";

        var page = await rig.ExtractAsync(1, ct);

        Assert.Equal(ExtractionSource.StoredScript, page.Source);
        Assert.Equal("Tablet 1", page.Data.GetProperty("name").GetString());
        Assert.Null(page.Breakage);
        Assert.Equal(2, model.Calls.Count);
        Assert.Equal(0, rig.Rewrites());
    }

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

    private sealed class Rig : IAsyncDisposable
    {
        private readonly StaticPageServer _site;
        private readonly ThrottledChromium _chromium;
        private readonly ScriptedExtractor _extractor;
        private readonly PlaywrightScriptRunner _runner;

        private Rig(StaticPageServer site, ThrottledChromium chromium, ScriptedExtractor extractor, ScriptStore store, FakeTimeProvider time, PlaywrightScriptRunner runner)
        {
            _runner = runner;
            _site = site;
            _chromium = chromium;
            _extractor = extractor;
            Store = store;
            Time = time;
            Page = number => Tablet(number, batteryClass: "battery");
            _site.PageFor = path => Page(int.Parse(path[(path.LastIndexOf('/') + 1)..], CultureInfo.InvariantCulture));
        }

        public ScriptStore Store { get; }

        public FakeTimeProvider Time { get; }

        public Func<int, string> Page { get; set; }

        public static async Task<Rig> StartAsync(string root, ScriptedChatClient model, ScriptRepairPolicy policy)
        {
            var site = StaticPageServer.Start(string.Empty);
            var chromium = await ThrottledChromium.LaunchAsync(new() { MinDelay = TimeSpan.Zero, Jitter = TimeSpan.Zero });
            var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
            var store = new ScriptStore(Path.Combine(root, "scripts"), timeProvider: time);
            var health = new ScriptHealthStore(Path.Combine(root, "health"), HealthOptions, time);
            var runner = new PlaywrightScriptRunner(chromium.Session);
            var extractor = new ScriptedExtractor(new ExtractionScriptAuthor(new ChatClientAgentFactory(model), chromium.Session, runner), runner, store, health)
            {
                RepairPolicy = policy,
            };
            return new Rig(site, chromium, extractor, store, time, runner);
        }

        public int Rewrites() => Store.CountRewrites(Url(0), Schema, TimeSpan.FromDays(30), Template);

        public Uri Url(int number) => new(_site.Url, $"tablets/{number}");

        // The first page authors the script and the rest fill the window, so every field has its baseline.
        public async Task AuthorAsync(CancellationToken cancellationToken)
        {
            var results = await ExtractAsync(Enumerable.Range(0, Pages), cancellationToken);
            Assert.Equal(ExtractionSource.Authored, results[0].Source);
            Assert.All(results.Skip(1), result => Assert.Equal(ExtractionSource.StoredScript, result.Source));
            Assert.Equal(ScriptHealthStatus.Healthy, results[^1].Health.Status);
        }

        public void RenameBatteryOnOddPages() =>
            Page = number => Tablet(number, batteryClass: number % 2 == 1 ? "power" : "battery");

        public async Task<IReadOnlyList<ScriptedExtraction<JsonElement>>> ExtractAsync(IEnumerable<int> numbers, CancellationToken cancellationToken)
        {
            var results = new List<ScriptedExtraction<JsonElement>>();
            foreach (var number in numbers)
            {
                results.Add(await ExtractAsync(number, cancellationToken));
            }

            return results;
        }

        public Task<ScriptedExtraction<JsonElement>> ExtractAsync(int number, CancellationToken cancellationToken) =>
            _extractor.ExtractAsync(Url(number), Schema, Template, cancellationToken);

        public async ValueTask DisposeAsync()
        {
            await _runner.DisposeAsync();
            await _chromium.DisposeAsync();
            await _site.DisposeAsync();
        }

        private static string Tablet(int number, string batteryClass) =>
            $"<h1>Tablet {number}</h1><span class=\"{batteryClass}\">{4000 + (number * 100)} mAh</span>";
    }
}
