using LibGit2Sharp;
using Microsoft.Extensions.Time.Testing;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Sample;

namespace Sanare.Core.Tests.Unit.Scripting;

public sealed class ScriptHealthReportTests : IDisposable
{
    private const string Capacity = "$.battery.capacityMah";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"sanare-report-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly ScriptStore _store;
    private readonly ScriptHealthStore _health;
    private readonly System.Text.Json.JsonElement _schema = SchemaJson.Create<Product>();

    public ScriptHealthReportTests()
    {
        _store = new ScriptStore(Path.Combine(_root, "scripts"), timeProvider: _time);
        _health = new ScriptHealthStore(Path.Combine(_root, "health"), new() { MinSamples = 10, WindowSize = 10 }, _time);
    }

    // ReSharper disable once NotAccessedPositionalProperty.Local - read reflectively by SchemaJson
    private sealed record Product(string? Name);

    private string Save(string url, string? template = null) =>
        Path.GetFileName(_store.Save(new Uri(url), _schema, "return \"{}\";", template: template).Path);

    private void Feed(string script, int baseline, int unfilledAfter)
    {
        for (var i = 0; i < baseline; i++)
        {
            Record(script, filled: true, i);
        }

        for (var i = 0; i < 10; i++)
        {
            Record(script, filled: i >= unfilledAfter, baseline + i);
        }
    }

    private void Record(string script, bool filled, int page) =>
        _health.Record(
            script,
            new ExtractionQuality([], [], [new FieldObservation(Capacity, 1, filled ? 1 : 0, 1, "f", null)]),
            new Uri($"https://shop.example/products/{page}"));

    private string SeedTwoHosts()
    {
        var healthy = Save("https://a.example/p/1", "a.example/p/**");
        var degraded = Save("https://a.example/q/1", "a.example/q/**");
        var decayed = Save("https://b.example/p/1", "b.example/p/**");
        Save("https://b.example/new/1");
        Feed(healthy, 10, 0);
        Feed(degraded, 10, 2);
        Feed(decayed, 10, 5);
        return decayed;
    }

    [Fact]
    public void List_ReturnsEveryScriptWithItsKeyHostAndTimes()
    {
        Assert.Empty(_store.List());

        var template = _store.Save(new Uri("https://a.example/p/1"), _schema, "return \"{}\";", template: "a.example/p/**");
        _time.Advance(TimeSpan.FromDays(2));
        var page = _store.Save(new Uri("https://b.example/new/1"), _schema, "return \"{}\";");
        _store.RecordVerification(new Uri("https://b.example/new/2"), _schema);
        _time.Advance(TimeSpan.FromDays(3));
        _store.RecordVerification(new Uri("https://b.example/new/1"), _schema);

        var scripts = _store.List();

        Assert.Equal(["a.example", "b.example"], scripts.Select(script => script.Host));
        Assert.Equal(["a.example/p/**", "https://b.example/new/1"], scripts.Select(script => script.Key));
        Assert.Equal(["a.example/p/**", null], scripts.Select(script => script.Template));
        Assert.Equal(Path.GetFileName(template.Path), scripts[0].File);
        Assert.Equal(Path.GetFileName(page.Path), scripts[1].File);
        Assert.Equal(template.AuthoredAt, scripts[0].AuthoredAt);
        Assert.Equal(_time.GetUtcNow(), scripts[1].VerifiedAt);
    }

    [Fact]
    public void GetReport_GroupsByHostAndCountsHealthyDegradedDecayedAndHealthlessScripts()
    {
        SeedTwoHosts();

        var report = _health.GetReport(_store);

        Assert.Equal(4, report.ScriptCount);
        Assert.True(report.HasDecay);
        Assert.Equal(["a.example", "b.example"], report.Hosts.Select(host => host.Host));
        var a = report.Hosts[0];
        var b = report.Hosts[1];
        Assert.Equal((1, 1, 0, 0), (a.Healthy, a.Degraded, a.Decayed, a.NoHealthYet));
        Assert.Equal((0, 0, 1, 1), (b.Healthy, b.Degraded, b.Decayed, b.NoHealthYet));
        Assert.Equal([ScriptHealthStatus.Degraded, ScriptHealthStatus.Healthy], a.Scripts.Select(script => script.Status));
        Assert.Equal(["battery.capacityMah fill 80% (baseline 100%)"], a.Scripts[0].Health!.Reasons);
        Assert.Equal(["battery.capacityMah fill 50% (baseline 100%)"], b.Scripts[0].Health!.Reasons);
        Assert.Null(b.Scripts[1].Health);
    }

    [Fact]
    public void GetReport_ForAScriptWhoseHealthFileIsCorruptReportsNoHealthYetInsteadOfFailing()
    {
        var script = Save("https://a.example/p/1");
        Directory.CreateDirectory(_health.Directory);
        File.WriteAllText(_health.PathFor(script), "{ not json");

        var entry = Assert.Single(Assert.Single(_health.GetReport(_store).Hosts).Scripts);

        Assert.Null(entry.Health);
    }

    [Fact]
    public void GetReport_OfAMissingStoreAndMissingHealthFolderIsEmpty()
    {
        var report = _health.GetReport(_store);

        Assert.Empty(report.Hosts);
        Assert.False(report.HasDecay);
    }

    [Fact]
    public void Render_PrintsOneBlockPerHostWithCountsAndReasons()
    {
        SeedTwoHosts();

        var text = HealthReportText.Render(_health.GetReport(_store)).ReplaceLineEndings("\n");

        Assert.Contains("a.example: 2 scripts, 1 healthy, 1 degraded, 0 decayed, 0 no health yet", text, StringComparison.Ordinal);
        Assert.Contains("b.example: 2 scripts, 0 healthy, 0 degraded, 1 decayed, 1 no health yet", text, StringComparison.Ordinal);
        Assert.Contains("    battery.capacityMah fill 50% (baseline 100%)", text, StringComparison.Ordinal);
        Assert.Contains("No health yet https://b.example/new/1", text, StringComparison.Ordinal);
        Assert.EndsWith("4 scripts on 2 hosts: 1 decayed, 1 degraded.", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_OfAnEmptyStoreSaysSoExplicitly() =>
        Assert.Equal("0 scripts stored, nothing to report.", HealthReportText.Render(new ScriptHealthReport([])));

    [Fact]
    public void Prune_RemovesTheHealthFileOfEveryScriptItRemovesAndKeepsTheOthers()
    {
        var old = Save("https://a.example/old/1");
        var oldHealthless = Save("https://a.example/old/2");
        Feed(old, 10, 0);
        _time.Advance(TimeSpan.FromDays(40));
        var fresh = Save("https://a.example/fresh/1");
        Feed(fresh, 10, 0);

        var removed = _store.Prune(TimeSpan.FromDays(30), _health);

        Assert.Equal(2, removed);
        Assert.False(File.Exists(_health.PathFor(old)));
        Assert.False(File.Exists(_health.PathFor(oldHealthless)));
        Assert.True(File.Exists(_health.PathFor(fresh)));
        Assert.Equal(["a.example"], _store.List().Select(script => script.Host));
        using var repository = new Repository(_store.Directory);
        Assert.False(repository.RetrieveStatus().IsDirty);
    }

    [Fact]
    public void Prune_WithoutAHealthStoreUsesTheStoresDefaultHealthFolder()
    {
        var store = new ScriptStore(Path.Combine(_root, "scripts"), timeProvider: _time);
        var script = Save("https://a.example/old/1");
        var health = new ScriptHealthStore(store.DefaultHealthDirectory, new() { MinSamples = 10, WindowSize = 10 }, _time);
        Feed(script, 10, 0);
        health.Record(script, new ExtractionQuality([], [], [new FieldObservation(Capacity, 1, 1, 1, "f", null)]));
        _time.Advance(TimeSpan.FromDays(40));

        store.Prune(TimeSpan.FromDays(30));

        Assert.False(File.Exists(health.PathFor(script)));
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_root, recursive: true);
    }
}
