using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;

namespace Sanare.Core.Tests.Unit.Scripting;

public sealed class FixtureStoreTests : IDisposable
{
    private const string Script = "shop-example-products-1a2b3c4d5e6f.csx";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"sanare-fixtures-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly Uri _url = new("https://shop.example/products/widget?id=1");

    private string FixtureDirectory => Path.Combine(_root, "fixtures");

    private FixtureStore Create(FixtureOptions? options = null) => new(FixtureDirectory, options, _time);

    private static string Page(string name) => $"<html><body><h1>{name}</h1><span data-testid=\"price\">9.99</span></body></html>";

    [Fact]
    public void Capture_DropsScriptsStylesCommentsAndTheirNoise()
    {
        const string html = """
            <!DOCTYPE html><html><head><meta charset="utf-8"><link rel="stylesheet" href="a.css">
            <title>Widget</title><style>h1{color:red}</style><script>var a = "<b>";</script></head>
            <body onload="init()"><!-- tracking --><noscript><img src="pixel.gif"></noscript>
            <svg viewBox="0 0 1 1"><svg><path d="M0"/></svg><g/></svg>
            <h1 style="color:red" class="title" data-track="x" data-testid="name" data-test-id="n2" ONCLICK="go()">Widget</h1>
            <img src="data:image/png;base64,AAAA" alt="logo"><img src="/real.png" alt="real">
            <input disabled value=1><br/></body></html>
            """;
        var store = Create();

        var fixture = store.Capture(Script, _url, html);

        var stored = store.ReadHtml(Script, fixture.ContentHash)!;
        Assert.Contains("<title>Widget</title>", stored, StringComparison.Ordinal);
        Assert.Contains("class=\"title\"", stored, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"name\"", stored, StringComparison.Ordinal);
        Assert.Contains("data-test-id=\"n2\"", stored, StringComparison.Ordinal);
        Assert.Contains("<img src=\"/real.png\" alt=\"real\">", stored, StringComparison.Ordinal);
        Assert.Contains("<input disabled value=1>", stored, StringComparison.Ordinal);
        Assert.Contains("<br />", stored, StringComparison.Ordinal);
        Assert.Contains("<!DOCTYPE html>", stored, StringComparison.Ordinal);
        foreach (var gone in new[] { "<script", "var a", "<style", "color:red", "<noscript", "pixel.gif", "<svg", "<path", "<meta", "<link", "tracking", "onload", "ONCLICK", "data-track", "data:image", "style=" })
        {
            Assert.DoesNotContain(gone, stored, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Capture_KeepsAttributeValuesThatLookLikeMarkup()
    {
        var store = Create();

        var fixture = store.Capture(Script, _url, "<a title=\"1 > 0\" href=\"/x\">Link</a><p>1 < 2</p>");

        Assert.Equal("<a title=\"1 > 0\" href=\"/x\">Link</a><p>1 < 2</p>", store.ReadHtml(Script, fixture.ContentHash));
    }

    [Fact]
    public void Capture_StoresGzippedHtmlAndMetadataBesideEachOther()
    {
        var store = Create();

        var fixture = store.Capture(Script, _url, Page("Widget"), baseline: "{\"name\":\"Widget\"}");

        var folder = Path.Combine(FixtureDirectory, Script);
        Assert.Equal(
            [$"{fixture.ContentHash}.html.gz", $"{fixture.ContentHash}.json"],
            Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        using var gzip = new GZipStream(File.OpenRead(Path.Combine(folder, $"{fixture.ContentHash}.html.gz")), CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        Assert.Equal(Page("Widget"), reader.ReadToEnd());
        Assert.Equal(_url, fixture.Url);
        Assert.Equal(_time.GetUtcNow(), fixture.CapturedAt);
        Assert.Equal("{\"name\":\"Widget\"}", fixture.Baseline);
        Assert.False(fixture.Truncated);
        Assert.Equal(Encoding.UTF8.GetByteCount(Page("Widget")), fixture.TrimmedBytes);
    }

    [Fact]
    public void Capture_OfTheSameTrimmedPageTwiceKeepsOneFixture()
    {
        var store = Create();
        var first = store.Capture(Script, _url, "<html><body><h1>Widget</h1><script>window.t = 1</script></body></html>", baseline: "{\"a\":1}");
        _time.Advance(TimeSpan.FromHours(1));

        var second = store.Capture(Script, new Uri("https://shop.example/products/widget?id=2"), "<html><body style=\"x\"><h1>Widget</h1><script>window.t = 2</script></body></html>");

        Assert.Equal(first.ContentHash, second.ContentHash);
        var only = Assert.Single(store.List(Script));
        Assert.Equal(_time.GetUtcNow(), only.CapturedAt);
        Assert.Equal("https://shop.example/products/widget?id=2", only.Url.ToString());
        Assert.Equal("{\"a\":1}", only.Baseline);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(FixtureDirectory, Script)).Length);
    }

    [Fact]
    public void Capture_OfADifferentPageAddsAFixtureAndListsNewestFirst()
    {
        var store = Create();
        var widget = store.Capture(Script, _url, Page("Widget"));
        _time.Advance(TimeSpan.FromMinutes(1));
        var gadget = store.Capture(Script, _url, Page("Gadget"));

        Assert.NotEqual(widget.ContentHash, gadget.ContentHash);
        Assert.Equal([gadget.ContentHash, widget.ContentHash], store.List(Script).Select(fixture => fixture.ContentHash));
    }

    [Fact]
    public void Capture_CutsAnOverCapPageAtATagBoundaryAndMarksIt()
    {
        var items = string.Concat(Enumerable.Range(0, 400).Select(i => $"<li class=\"item\">Item number {i}</li>"));
        var html = $"<html><body><ul>{items}</ul></body></html>";
        var store = Create(new FixtureOptions { MaxTrimmedBytes = 2048 });

        var fixture = store.Capture(Script, _url, html);

        var stored = store.ReadHtml(Script, fixture.ContentHash)!;
        Assert.True(fixture.Truncated);
        Assert.True(fixture.TrimmedBytes <= 2048);
        Assert.Equal(Encoding.UTF8.GetByteCount(stored), fixture.TrimmedBytes);
        Assert.EndsWith("</li><!-- sanare:truncated -->", stored, StringComparison.Ordinal);
        Assert.StartsWith("<html><body><ul><li", stored, StringComparison.Ordinal);
    }

    [Fact]
    public void Capture_MeasuresTheCapAfterTrimmingNotBefore()
    {
        var noisy = $"<html><body><h1>Widget</h1><script>{new string('x', 5000)}</script></body></html>";
        var store = Create(new FixtureOptions { MaxTrimmedBytes = 2048 });

        var fixture = store.Capture(Script, _url, noisy);

        Assert.False(fixture.Truncated);
        Assert.Equal("<html><body><h1>Widget</h1></body></html>", store.ReadHtml(Script, fixture.ContentHash));
    }

    [Fact]
    public void Capture_KeepsAtMostTheCapPerScriptWithTheBaselineFixturePinned()
    {
        var store = Create(new FixtureOptions { MaxPerScript = 3 });
        var baseline = store.Capture(Script, _url, Page("baseline"), baseline: "{}");
        foreach (var name in new[] { "b", "c", "d", "e" })
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            store.Capture(Script, _url, Page(name));
        }

        var kept = store.List(Script);

        Assert.Equal(3, kept.Count);
        Assert.Contains(kept, fixture => fixture.ContentHash == baseline.ContentHash && fixture.Pinned);
        Assert.Equal(2, kept.Count(fixture => !fixture.Pinned));
        Assert.Equal(
            [Page("e"), Page("d")],
            kept.Where(fixture => !fixture.Pinned).Select(fixture => store.ReadHtml(Script, fixture.ContentHash)));
        Assert.Equal(6, Directory.GetFiles(Path.Combine(FixtureDirectory, Script)).Length);
    }

    [Fact]
    public void Capture_PinsOnlyTheNewestBaselineFixture()
    {
        var store = Create(new FixtureOptions { MaxPerScript = 2 });
        var older = store.Capture(Script, _url, Page("older"), baseline: "{}");
        _time.Advance(TimeSpan.FromMinutes(1));
        var newer = store.Capture(Script, _url, Page("newer"), baseline: "{}");

        var kept = store.List(Script);

        Assert.Equal(2, kept.Count);
        Assert.True(kept.Single(fixture => fixture.ContentHash == newer.ContentHash).Pinned);
        Assert.False(kept.Single(fixture => fixture.ContentHash == older.ContentHash).Pinned);
    }

    [Fact]
    public void Capture_EvictsTheOldestUnpinnedFixturesAcrossScriptsWhenTheTotalIsOverTheCap()
    {
        var probe = Create();
        var size = SizeOf(probe, Script, probe.Capture(Script, _url, Page("probe")));
        probe.Remove(Script);
        var store = Create(new FixtureOptions { MaxTotalBytes = size * 3 + size / 2 });
        const string other = "shop-example-other-aaaaaaaaaaaa.csx";

        var oldestOfOther = store.Capture(other, _url, Page("p1"));
        _time.Advance(TimeSpan.FromMinutes(1));
        var pinned = store.Capture(Script, _url, Page("p2"), baseline: "{}");
        _time.Advance(TimeSpan.FromMinutes(1));
        store.Capture(other, _url, Page("p3"));
        _time.Advance(TimeSpan.FromMinutes(1));
        var newest = store.Capture(Script, _url, Page("p4"));

        Assert.DoesNotContain(store.List(other), fixture => fixture.ContentHash == oldestOfOther.ContentHash);
        Assert.Contains(store.List(Script), fixture => fixture.ContentHash == pinned.ContentHash);
        Assert.Contains(store.List(Script), fixture => fixture.ContentHash == newest.ContentHash);
        Assert.Equal(3, store.List(Script).Count + store.List(other).Count);
    }

    [Fact]
    public void Capture_NeverEvictsThePinnedFixtureOrTheOneJustCapturedEvenOverTheTotalCap()
    {
        var store = Create(new FixtureOptions { MaxTotalBytes = 1 });
        var pinned = store.Capture(Script, _url, Page("baseline"), baseline: "{}");
        _time.Advance(TimeSpan.FromMinutes(1));

        var latest = store.Capture(Script, _url, Page("latest"));

        Assert.Equal([latest.ContentHash, pinned.ContentHash], store.List(Script).Select(fixture => fixture.ContentHash));
    }

    [Fact]
    public void SetBaseline_PinsTheFixtureAndKeepsItThroughTheCap()
    {
        var store = Create(new FixtureOptions { MaxPerScript = 2 });
        var first = store.Capture(Script, _url, Page("first"));

        Assert.NotNull(store.SetBaseline(Script, first.ContentHash, "{\"ok\":true}"));
        _time.Advance(TimeSpan.FromMinutes(1));
        store.Capture(Script, _url, Page("second"));
        _time.Advance(TimeSpan.FromMinutes(1));
        store.Capture(Script, _url, Page("third"));

        var kept = store.List(Script);
        Assert.Contains(kept, fixture => fixture.ContentHash == first.ContentHash && fixture.Pinned && fixture.Baseline == "{\"ok\":true}");
        Assert.Equal(2, kept.Count);
        Assert.Null(store.SetBaseline(Script, "00ff", "{}"));
    }

    [Fact]
    public void List_AndReadHtml_OfAnUnknownScriptAreEmpty()
    {
        var store = Create();

        Assert.Empty(store.List(Script));
        Assert.Null(store.ReadHtml(Script, "abcdef"));
        Assert.False(Directory.Exists(FixtureDirectory));
    }

    [Fact]
    public void List_IgnoresAFixtureWhoseMetadataIsCorruptAndCaptureCleansItsOrphan()
    {
        var store = Create();
        var broken = store.Capture(Script, _url, Page("broken"));
        File.WriteAllText(Path.Combine(FixtureDirectory, Script, $"{broken.ContentHash}.json"), "{ not json");

        Assert.Empty(store.List(Script));
        var fine = store.Capture(Script, _url, Page("fine"));

        Assert.All(Directory.GetFiles(Path.Combine(FixtureDirectory, Script)), path => Assert.StartsWith(fine.ContentHash, Path.GetFileName(path), StringComparison.Ordinal));
    }

    [Fact]
    public void Remove_DeletesOnlyThatScriptsFixtures()
    {
        var store = Create();
        const string other = "shop-example-other-aaaaaaaaaaaa.csx";
        store.Capture(Script, _url, Page("one"));
        store.Capture(other, _url, Page("two"));

        store.Remove(Script);

        Assert.Empty(store.List(Script));
        Assert.Single(store.List(other));
    }

    [Theory]
    [InlineData("")]
    [InlineData("..\\evil.csx")]
    [InlineData("a/b.csx")]
    public void Capture_RejectsAScriptFileThatIsNotAFileName(string scriptFile) =>
        Assert.ThrowsAny<ArgumentException>(() => Create().Capture(scriptFile, _url, Page("x")));

    [Fact]
    public void Options_RejectLimitsThatCannotHoldAFixture()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Create(new FixtureOptions { MaxTrimmedBytes = 10 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Create(new FixtureOptions { MaxPerScript = 1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Create(new FixtureOptions { MaxTotalBytes = 0 }));
    }

    [Fact]
    public void Defaults_AreTheDocumentedLimits()
    {
        var options = new FixtureOptions();

        Assert.Equal(512 * 1024, options.MaxTrimmedBytes);
        Assert.Equal(5, options.MaxPerScript);
        Assert.Equal(50L * 1024 * 1024, options.MaxTotalBytes);
    }

    [Fact]
    public void ScriptStore_DefaultFixtureDirectorySitsBesideTheScriptsAndHealth()
    {
        Assert.Equal(Path.Combine(_root, "fixtures"), new ScriptStore(Path.Combine(_root, "scripts")).DefaultFixtureDirectory);
        Assert.Equal(Path.Combine(_root, "mine.fixtures"), new ScriptStore(Path.Combine(_root, "mine")).DefaultFixtureDirectory);
    }

    [Fact]
    public void ScriptStore_DeleteRemovesTheScriptsFixtures()
    {
        var scripts = new ScriptStore(Path.Combine(_root, "scripts"), timeProvider: _time);
        var schema = SchemaJson.Create<Product>();
        var saved = scripts.Save(_url, schema, "return \"{}\";");
        var other = scripts.Save(new Uri("https://shop.example/other"), schema, "return \"{}\";");
        var store = Create();
        store.Capture(Path.GetFileName(saved.Path), _url, Page("one"));
        store.Capture(Path.GetFileName(other.Path), _url, Page("two"));

        scripts.Delete(_url, schema, null, store);

        Assert.Empty(store.List(Path.GetFileName(saved.Path)));
        Assert.Single(store.List(Path.GetFileName(other.Path)));
    }

    [Fact]
    public void ScriptStore_PruneRemovesTheFixturesOfTheScriptsItRemovesOnly()
    {
        var scripts = new ScriptStore(Path.Combine(_root, "scripts"), timeProvider: _time);
        var schema = SchemaJson.Create<Product>();
        var stale = scripts.Save(_url, schema, "return \"{}\";");
        _time.Advance(TimeSpan.FromDays(90));
        var fresh = scripts.Save(new Uri("https://shop.example/fresh"), schema, "return \"{}\";");
        var store = Create();
        store.Capture(Path.GetFileName(stale.Path), _url, Page("stale"));
        store.Capture(Path.GetFileName(fresh.Path), _url, Page("fresh"));

        var removed = scripts.Prune(TimeSpan.FromDays(60), new ScriptHealthStore(Path.Combine(_root, "health")), store);

        Assert.Equal(1, removed);
        Assert.Empty(store.List(Path.GetFileName(stale.Path)));
        Assert.Single(store.List(Path.GetFileName(fresh.Path)));
    }

    // ReSharper disable once NotAccessedPositionalProperty.Local - read reflectively by SchemaJson
    private sealed record Product(string? Name);

    private static long SizeOf(FixtureStore store, string scriptFile, Fixture fixture) =>
        Directory.GetFiles(Path.Combine(store.Directory, scriptFile), $"{fixture.ContentHash}.*").Sum(path => new FileInfo(path).Length);

    public void Dispose()
    {
        if (!Directory.Exists(_root))
        {
            return;
        }

        // Git marks object files read-only, which Directory.Delete refuses on Windows.
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_root, recursive: true);
    }
}
