using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;

namespace Sanare.Core.Tests.Unit.Scripting;

public sealed class ScriptHealthStoreTests : IDisposable
{
    private const string Script = "shop.example-products-1a2b3c4d5e6f.csx";
    private const string Capacity = "$.battery.capacityMah";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"sanare-health-{Guid.NewGuid():N}");

    private static ExtractionQuality Quality(string path, bool filled, bool valid = true) =>
        new([], [], [new FieldObservation(path, 1, filled ? 1 : 0, valid ? 1 : 0, "f", null)]);

    private ScriptHealthStore Store(ExtractionHealthOptions? options = null) => new(_directory, options);

    private static void Feed(ScriptHealthStore store, string path, int count, Func<int, bool> filled, Func<int, bool>? valid = null)
    {
        for (var i = 0; i < count; i++)
        {
            store.Record(Script, Quality(path, filled(i), valid?.Invoke(i) ?? true), new Uri($"https://shop.example/products/{i}"));
        }
    }

    [Fact]
    public void Record_BeforeMinSamples_IsHealthyAndStoresNoBaseline()
    {
        var store = Store();

        Feed(store, Capacity, 9, _ => false);
        var health = store.Get(Script);

        Assert.Equal(ScriptHealthStatus.Healthy, health.Status);
        var path = Assert.Single(health.Paths);
        Assert.Null(path.BaselineFill);
        Assert.Null(path.BaselineValid);
    }

    [Fact]
    public void Record_AtMinSamples_FreezesTheBaselineAndKeepsItWhileTheWindowMoves()
    {
        var store = Store(new() { MinSamples = 10, WindowSize = 20 });

        Feed(store, Capacity, 10, i => i != 0);
        Feed(store, Capacity, 40, _ => true);
        var path = Assert.Single(store.Get(Script).Paths);

        Assert.Equal(0.9, path.BaselineFill);
        Assert.Equal(1d, path.FillRate);
    }

    [Fact]
    public void Record_WhenFillFallsFrom96To48Percent_IsDecayedAndNamesThePathAndBothRates()
    {
        var store = Store(new() { MinSamples = 25, WindowSize = 50 });

        Feed(store, Capacity, 25, i => i != 0);
        Feed(store, Capacity, 50, i => i % 25 < 12);
        var health = store.Get(Script);

        Assert.Equal(ScriptHealthStatus.Decayed, health.Status);
        Assert.Equal(["battery.capacityMah fill 48% (baseline 96%)"], health.Reasons);
    }

    [Fact]
    public void Record_WhenValuesStayFilledButStopBeingValid_IsDecayed()
    {
        var store = Store(new() { MinSamples = 100, WindowSize = 100 });

        Feed(store, "$.price", 100, _ => true, i => i != 0);
        Feed(store, "$.price", 100, _ => true, i => i % 5 == 0);
        var health = store.Get(Script);

        Assert.Equal(ScriptHealthStatus.Decayed, health.Status);
        Assert.Equal(["price valid 20% (baseline 99%)"], health.Reasons);
        Assert.Equal(1d, Assert.Single(health.Paths).FillRate);
    }

    [Fact]
    public void Record_DatesTheFirstDecayAndClearsItOnRecovery()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        var store = new ScriptHealthStore(_directory, new() { MinSamples = 10, WindowSize = 10 }, time);

        Feed(store, Capacity, 10, _ => true);
        Assert.Null(store.Get(Script).DecayedSince);

        Feed(store, Capacity, 6, _ => false);
        var first = time.GetUtcNow();
        time.Advance(TimeSpan.FromDays(2));
        Feed(store, Capacity, 1, _ => false);

        Assert.Equal(first, store.Get(Script).DecayedSince);

        Feed(store, Capacity, 10, _ => true);

        Assert.Null(store.Get(Script).DecayedSince);
        Assert.Equal(ScriptHealthStatus.Healthy, store.Get(Script).Status);
    }

    [Fact]
    public void ResetRecent_KeepsTheBaselineAndJudgesAgainOnlyOnceMinSamplesNewValuesExist()
    {
        var store = Store(new() { MinSamples = 10, WindowSize = 10 });
        Feed(store, Capacity, 10, _ => true);
        Feed(store, Capacity, 10, _ => false);
        Assert.Equal(ScriptHealthStatus.Decayed, store.Get(Script).Status);

        store.ResetRecent(Script);

        var reset = store.Get(Script);
        Assert.Equal(ScriptHealthStatus.Healthy, reset.Status);
        Assert.Null(reset.DecayedSince);
        Assert.Equal(1d, Assert.Single(reset.Paths).BaselineFill);

        Feed(store, Capacity, 9, _ => false);
        Assert.Equal(ScriptHealthStatus.Healthy, store.Get(Script).Status);

        Feed(store, Capacity, 1, _ => false);
        Assert.Equal(ScriptHealthStatus.Decayed, store.Get(Script).Status);
    }
    [Fact]
    public void Record_WhenAFieldIsStablyFilledFortyPercentOfTheTime_IsHealthy()
    {
        var store = Store();

        Feed(store, "$.ean", 100, i => i % 5 < 2);

        Assert.Equal(ScriptHealthStatus.Healthy, store.Get(Script).Status);
    }

    [Fact]
    public void Record_WhenTheFallIsSmallerThanTheDropThreshold_IsDegraded()
    {
        var store = Store(new() { MinSamples = 20, WindowSize = 20 });

        Feed(store, Capacity, 20, _ => true);
        Feed(store, Capacity, 20, i => i % 5 != 0);
        var health = store.Get(Script);

        Assert.Equal(ScriptHealthStatus.Degraded, health.Status);
        Assert.Equal(["battery.capacityMah fill 80% (baseline 100%)"], health.Reasons);
    }

    [Fact]
    public void Record_ReportsTheWorstStatusOfAnyPath()
    {
        var store = Store(new() { MinSamples = 10, WindowSize = 10 });

        for (var i = 0; i < 20; i++)
        {
            store.Record(
                Script,
                new([], [], [new FieldObservation("$.name", 1, 1, 1, "n", null), new FieldObservation("$.sku", 1, i < 10 ? 1 : 0, 1, "s", null)]));
        }

        var health = store.Get(Script);

        Assert.Equal(ScriptHealthStatus.Decayed, health.Status);
        Assert.Equal(
            [("$.name", ScriptHealthStatus.Healthy), ("$.sku", ScriptHealthStatus.Decayed)],
            health.Paths.Select(path => (path.Path, path.Status)));
    }

    [Fact]
    public void Record_WhenAFieldDisappearsFromTheData_CountsItAsUnfilled()
    {
        var store = Store(new() { MinSamples = 10, WindowSize = 10 });

        Feed(store, "$.name", 10, _ => true);
        for (var i = 0; i < 10; i++)
        {
            store.Record(Script, Quality("$.other", filled: true));
        }

        var health = store.Get(Script);

        Assert.Equal(ScriptHealthStatus.Decayed, health.Status);
        Assert.Equal(["name fill 0% (baseline 100%)"], health.Reasons);
    }

    [Fact]
    public void Record_KeepsTheBaselineWhenTheScriptIsRewrittenAndReturnsDifferentValues()
    {
        var store = Store(new() { MinSamples = 10, WindowSize = 10 });
        Feed(store, Capacity, 10, _ => true);

        store.Record(Script, new([], [], [new FieldObservation(Capacity, 1, 1, 1, "another-fingerprint", 16)]));
        var path = Assert.Single(store.Get(Script).Paths);

        Assert.Equal(1d, path.BaselineFill);
        Assert.Equal(11, store.Get(Script).Observations);
    }

    [Fact]
    public void Record_NeverHoldsMoreThanWindowSizeEntries()
    {
        var store = Store(new() { MinSamples = 5, WindowSize = 8 });

        Feed(store, Capacity, 30, _ => true);

        using var file = JsonDocument.Parse(File.ReadAllText(store.PathFor(Script)));
        var state = file.RootElement.GetProperty("paths").GetProperty(Capacity);
        Assert.Equal(8, state.GetProperty("fill").GetArrayLength());
        Assert.Equal(8, state.GetProperty("valid").GetArrayLength());
        Assert.True(state.GetProperty("fingerprints").GetArrayLength() <= 5);
        Assert.True(state.GetProperty("referenceUrls").GetArrayLength() <= 3);
    }

    [Fact]
    public void Record_KeepsAFewReferenceUrlsWhereThePathWasFilledAndValid()
    {
        var store = Store();

        store.Record(Script, Quality(Capacity, filled: true), new Uri("https://shop.example/products/1"));
        store.Record(Script, Quality(Capacity, filled: false), new Uri("https://shop.example/products/2"));
        store.Record(Script, Quality(Capacity, filled: true, valid: false), new Uri("https://shop.example/products/3"));
        store.Record(Script, Quality(Capacity, filled: true), new Uri("https://shop.example/products/4"));

        Assert.Equal(
            ["https://shop.example/products/1", "https://shop.example/products/4"],
            Assert.Single(store.Get(Script).Paths).ReferenceUrls);
    }

    [Fact]
    public void Record_WhenRuleFailuresPileUp_LowersTheValidRateUntilDecayed()
    {
        var rules = new QualityRules().Add("$.price", value => value.GetDouble() > 0, "positive");
        var store = Store(new() { MinSamples = 20, WindowSize = 20, Rules = rules });
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"price":{"type":["number","null"]}}}""");

        for (var i = 0; i < 40; i++)
        {
            var price = i < 20 || i % 5 == 0 ? 10 : -1;
            var quality = JsonSchemaChecker.Observe(JsonDocument.Parse($$"""{"price":{{price}}}""").RootElement, schema, store.Rules);
            store.Record(Script, quality, new Uri($"https://shop.example/products/{i}"));
        }

        var health = store.Get(Script);

        Assert.Equal(ScriptHealthStatus.Decayed, health.Status);
        Assert.Equal(["price valid 20% (baseline 100%)"], health.Reasons);
    }

    private static ExtractionQuality Page(string path, string value, int? bucket = null) =>
        new([], [], [new FieldObservation(path, 1, 1, 1, value, bucket)]);

    private void Pages(ScriptHealthStore store, int from, int count, Func<int, string> value, string path = "$.title")
    {
        for (var i = from; i < from + count; i++)
        {
            store.Record(Script, Page(path, value(i)), new Uri($"https://shop.example/products/{i}"));
        }
    }

    [Fact]
    public void Record_WhenAVariedPathReturnsOneValueOnManyDistinctPages_IsDecayedWithTheConstantReason()
    {
        var store = Store(new() { MinSamples = 12, WindowSize = 50 });

        Pages(store, 0, 12, i => $"title-{i}");
        Pages(store, 12, 6, _ => "Welcome");
        var health = store.Get(Script);

        Assert.Equal(ScriptHealthStatus.Decayed, health.Status);
        Assert.Equal(["title constant across 6 pages"], health.Reasons);
        Assert.Equal(6, Assert.Single(health.Paths).ConstantPages);
    }

    [Fact]
    public void Record_WhenTheSamePageIsExtractedRepeatedly_IsNotConstant()
    {
        var store = Store(new() { MinSamples = 12 });
        Pages(store, 0, 12, i => $"title-{i}");

        for (var i = 0; i < 8; i++)
        {
            store.Record(Script, Page("$.title", "Welcome"), new Uri("https://shop.example/products/99"));
        }

        Assert.Equal(ScriptHealthStatus.Healthy, store.Get(Script).Status);
    }

    [Fact]
    public void Record_WhenThePathWasConstantAtTheBaseline_IsNeverConstant()
    {
        var store = Store(new() { MinSamples = 12 });

        Pages(store, 0, 30, _ => "EUR", "$.currency");

        Assert.Equal(ScriptHealthStatus.Healthy, store.Get(Script).Status);
    }

    [Fact]
    public void Record_WhenABooleanLikePathFlipsBetweenTwoValues_IsNeverConstant()
    {
        var store = Store(new() { MinSamples = 12 });

        Pages(store, 0, 12, i => i % 2 == 0 ? "a" : "b", "$.inStock");
        Pages(store, 12, 8, _ => "a", "$.inStock");

        Assert.Equal(ScriptHealthStatus.Healthy, store.Get(Script).Status);
    }

    [Fact]
    public void Record_WhenFewerThanMinDistinctPagesAgree_IsHealthy()
    {
        var store = Store(new() { MinSamples = 12, MinDistinctPages = 8 });

        Pages(store, 0, 12, i => $"title-{i}");
        Pages(store, 12, 7, _ => "Welcome");

        Assert.Equal(ScriptHealthStatus.Healthy, store.Get(Script).Status);
    }

    [Fact]
    public void Record_WhenConstantValueDetectionIsOffOrThePathExcluded_IsHealthy()
    {
        var off = Store(new() { MinSamples = 12, DetectConstantValues = false });
        Pages(off, 0, 12, i => $"title-{i}");
        Pages(off, 12, 8, _ => "Welcome");

        Assert.Equal(ScriptHealthStatus.Healthy, off.Get(Script).Status);

        Directory.Delete(_directory, recursive: true);
        var excluded = Store(new() { MinSamples = 12, ConstantValueExcludedPaths = ["$.title"] });
        Pages(excluded, 0, 12, i => $"title-{i}");
        Pages(excluded, 12, 8, _ => "Welcome");

        Assert.Equal(ScriptHealthStatus.Healthy, excluded.Get(Script).Status);
    }

    [Fact]
    public void Record_WhenTheValueVariesAgain_RecoversFromConstant()
    {
        var store = Store(new() { MinSamples = 12 });
        Pages(store, 0, 12, i => $"title-{i}");
        Pages(store, 12, 6, _ => "Welcome");

        Pages(store, 18, 1, i => $"title-{i}");

        Assert.Equal(ScriptHealthStatus.Healthy, store.Get(Script).Status);
    }

    [Fact]
    public void Record_KeepsOnlyHashesOfPagesAndValuesForTheConstantSignal()
    {
        var description = string.Concat(Enumerable.Repeat("A sturdy ceramic mug that keeps coffee warm. ", 120));
        var store = Store();
        var schema = SchemaJson.Parse("{}");

        var quality = JsonSchemaChecker.Observe(JsonDocument.Parse($$"""{"description":"{{description}}"}""").RootElement, schema);
        store.Record(Script, quality, new Uri("https://shop.example/products/42"));

        var content = File.ReadAllText(store.PathFor(Script));
        Assert.DoesNotContain("ceramic", content, StringComparison.Ordinal);
        Assert.True(content.Length < 1500, $"The health file holds {content.Length} characters.");
    }

    [Fact]
    public void Record_WhenAnOldFileLacksThePageWindow_KeepsItsHistoryAndStartsThePageWindowEmpty()
    {
        var store = Store();
        Directory.CreateDirectory(_directory);
        File.WriteAllText(store.PathFor(Script), """{"version":1,"observations":3,"paths":{"$.a":{"seen":3,"fill":[1],"valid":[1],"fingerprints":[],"referenceUrls":[]}}}""");

        var health = store.Record(Script, Quality(Capacity, filled: true), new Uri("https://shop.example/products/1"));

        Assert.Equal(4, health.Observations);
        Assert.Equal(ScriptHealthStatus.Healthy, health.Status);
    }
    [Theory]
    [InlineData("not json at all")]
    [InlineData("{\"version\":1,\"observations\":3,\"paths\":{\"$.a\":{\"seen\":3,\"fill\":[1,1")]
    [InlineData("{\"version\":1,\"paths\":{\"$.a\":null}}")]
    [InlineData("{\"version\":99,\"paths\":{}}")]
    public void Record_WhenTheFileIsCorrupt_ResetsThatScriptsHistory(string content)
    {
        var store = Store();
        Directory.CreateDirectory(_directory);
        File.WriteAllText(store.PathFor(Script), content);

        var health = store.Record(Script, Quality(Capacity, filled: true));

        Assert.Equal(ScriptHealthStatus.Healthy, health.Status);
        Assert.Equal(1, health.Observations);
        Assert.Equal(1d, Assert.Single(store.Get(Script).Paths).FillRate);
    }

    [Fact]
    public void Get_WhenTheFileIsCorrupt_IsHealthy()
    {
        var store = Store();
        Directory.CreateDirectory(_directory);
        File.WriteAllText(store.PathFor(Script), "{");

        AssertUnrecorded(store.Get(Script));
    }

    [Fact]
    public void Get_WithoutARecording_IsHealthyAndWritesNothing()
    {
        var store = Store();

        AssertUnrecorded(store.Get(Script));
        Assert.False(Directory.Exists(_directory));
    }

    private static void AssertUnrecorded(ScriptHealth health)
    {
        Assert.Equal(ScriptHealthStatus.Healthy, health.Status);
        Assert.Equal(0, health.Observations);
        Assert.Empty(health.Paths);
        Assert.Empty(health.Reasons);
    }

    [Fact]
    public void Record_PersistsAcrossStoreInstances()
    {
        var options = new ExtractionHealthOptions { MinSamples = 10, WindowSize = 10 };
        Feed(Store(options), Capacity, 10, _ => true);

        var other = Store(options);
        Feed(other, Capacity, 10, _ => false);
        var health = Store(options).Get(Script);

        Assert.Equal(20, health.Observations);
        Assert.Equal(ScriptHealthStatus.Decayed, health.Status);
        Assert.Equal(["battery.capacityMah fill 0% (baseline 100%)"], health.Reasons);
    }

    [Fact]
    public async Task Record_FromConcurrentStoresAndTasks_LosesNoObservationAndKeepsTheFileValid()
    {
        var stores = new[] { Store(), Store() };

        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(
            () => stores[i % 2].Record(Script, Quality(Capacity, filled: true)),
            TestContext.Current.CancellationToken)));

        Assert.Equal(40, Store().Get(Script).Observations);
        using var file = JsonDocument.Parse(File.ReadAllText(stores[0].PathFor(Script)));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.tmp"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("../evil.csx")]
    [InlineData("sub/dir.csx")]
    public void PathFor_RejectsAnythingButAFileName(string scriptFile)
    {
        Assert.ThrowsAny<ArgumentException>(() => Store().PathFor(scriptFile));
    }

    [Fact]
    public void Constructor_RejectsOptionsThatCannotDetectDecay()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Store(new() { MinSamples = 60, WindowSize = 50 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Store(new() { DegradedThreshold = 0.5, DropThreshold = 0.3 }));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
