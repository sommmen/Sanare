using LibGit2Sharp;
using Microsoft.Extensions.Time.Testing;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;

namespace Sanare.Core.Tests.Unit.Scripting;

public sealed class ScriptHealthSyncTests : IDisposable
{
    private const string Capacity = "$.battery.capacityMah";
    private const string Branch = ScriptStore.HealthBranch;

    private static readonly ExtractionHealthOptions Options = new() { WindowSize = 20, MinSamples = 10 };
    private static readonly Uri Page = new("https://shop.example/products/widget");

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"sanare-health-sync-{Guid.NewGuid():N}");
    private readonly string _remote;
    private readonly System.Text.Json.JsonElement _schema = SchemaJson.Parse("""{"type":"object","properties":{"name":{"type":"string"}}}""");
    private int _machines;

    public ScriptHealthSyncTests()
    {
        _remote = Path.Combine(_root, "remote");
        Repository.Init(_remote, isBare: true);
    }

    private sealed record Machine(ScriptStore Store, ScriptHealthStore Health, FakeTimeProvider Time)
    {
        public string Script => ScriptStore.FileName(Page, SchemaJson.Parse("""{"type":"object","properties":{"name":{"type":"string"}}}"""));
    }

    private Machine NewMachine(bool syncHealth = true, string? remote = null)
    {
        var folder = Path.Combine(_root, $"machine{++_machines}");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        var store = new ScriptStore(Path.Combine(folder, "scripts"), remote ?? new Uri(_remote).AbsoluteUri, time) { SyncHealth = syncHealth };
        return new Machine(store, new ScriptHealthStore(store.DefaultHealthDirectory, Options, time), time);
    }

    private static void Record(Machine machine, int count, bool filled)
    {
        for (var i = 0; i < count; i++)
        {
            machine.Time.Advance(TimeSpan.FromMinutes(1));
            var quality = new ExtractionQuality([], [], [new FieldObservation(Capacity, 1, filled ? 1 : 0, 1, "f", null)]);
            machine.Health.Record(machine.Script, quality, new Uri($"https://shop.example/products/{machine.Time.GetUtcNow().Ticks}"));
        }
    }

    private static PathHealth CapacityOf(ScriptHealthReport report) =>
        Assert.Single(Assert.Single(Assert.Single(report.Hosts).Scripts).Health!.Paths);

    private static string[] HealthFilesOnRemote(string remote)
    {
        using var repository = new Repository(remote);
        var tip = repository.Branches[Branch]?.Tip;
        return tip is null ? [] : [.. Files(tip.Tree, string.Empty)];

        static IEnumerable<string> Files(Tree tree, string prefix) =>
            tree.SelectMany(entry => entry.Target is Tree child ? Files(child, $"{prefix}{entry.Name}/") : [$"{prefix}{entry.Name}"]);
    }

    [Fact]
    public void Sync_WithHealthSync_MakesHealthWrittenOnOneMachineVisibleOnAnother()
    {
        var first = NewMachine();
        var second = NewMachine();
        first.Store.Save(Page, _schema, "return \"{}\";");
        Record(first, 10, filled: true);
        Record(first, 10, filled: false);

        first.Store.Sync(first.Health);
        second.Store.Sync(second.Health);

        Assert.Null(first.Store.LastSyncError);
        Assert.Null(second.Store.LastSyncError);
        var entry = Assert.Single(Assert.Single(second.Health.GetReport(second.Store).Hosts).Scripts);
        Assert.Equal(ScriptHealthStatus.Decayed, entry.Status);
        Assert.Equal(20, entry.Health!.Observations);
        var remoteFiles = Assert.Single(HealthFilesOnRemote(_remote));
        Assert.Matches($@"^health/[0-9a-f-]{{36}}/{System.Text.RegularExpressions.Regex.Escape(first.Script)}\.health\.json$", remoteFiles);
    }

    [Fact]
    public void GetReport_UnionsTheObservationsOfBothMachinesIntoOneWindow()
    {
        var first = NewMachine();
        var second = NewMachine();
        first.Store.Save(Page, _schema, "return \"{}\";");
        Record(first, 5, filled: true);
        second.Time.Advance(TimeSpan.FromHours(1));
        second.Store.Sync(second.Health);
        Record(second, 5, filled: false);

        first.Store.Sync(first.Health);
        second.Store.Sync(second.Health);
        first.Store.Sync(first.Health);

        Assert.Equal(0.5, CapacityOf(second.Health.GetReport(second.Store)).FillRate, 6);
        Assert.Equal(0.5, CapacityOf(first.Health.GetReport(first.Store)).FillRate, 6);
        Assert.Equal(10, second.Health.GetReport(second.Store).Hosts[0].Scripts[0].Health!.Observations);
    }

    [Fact]
    public void Sync_WithHealthSync_KeepsEachMachineInItsOwnFolderAndCommitsOnlyWhenSomethingChanged()
    {
        var first = NewMachine();
        var second = NewMachine();
        first.Store.Save(Page, _schema, "return \"{}\";");
        Record(first, 3, filled: true);
        first.Store.Sync(first.Health);
        second.Store.Sync(second.Health);
        Record(second, 3, filled: true);

        second.Store.Sync(second.Health);
        var commitsAfterSecond = HealthCommits();
        second.Store.Sync(second.Health);
        first.Store.Sync(first.Health);

        Assert.Equal(2, commitsAfterSecond);
        Assert.Equal(commitsAfterSecond, HealthCommits());
        Assert.Equal(2, HealthFilesOnRemote(_remote).Select(path => path.Split('/')[1]).Distinct().Count());
        Assert.NotEqual(File.ReadAllText(first.Store.DefaultMachineIdFile), File.ReadAllText(second.Store.DefaultMachineIdFile));
    }

    [Fact]
    public void Sync_WithHealthSync_DeletesThisMachinesFileForAPrunedScript()
    {
        var machine = NewMachine();
        machine.Store.Save(Page, _schema, "return \"{}\";");
        Record(machine, 3, filled: true);
        machine.Store.Sync(machine.Health);
        Assert.Single(HealthFilesOnRemote(_remote));
        machine.Time.Advance(TimeSpan.FromDays(40));

        machine.Store.Prune(TimeSpan.FromDays(30), machine.Health);
        machine.Store.Sync(machine.Health);

        Assert.Empty(HealthFilesOnRemote(_remote));
        Assert.Null(machine.Store.LastSyncError);
    }

    [Fact]
    public void Sync_WithHealthSyncOff_CreatesNoHealthBranchCommitOrMachineId()
    {
        var machine = NewMachine(syncHealth: false);
        machine.Store.Save(Page, _schema, "return \"{}\";");
        Record(machine, 3, filled: true);
        machine.Store.Sync(machine.Health);

        using var remote = new Repository(_remote);
        Assert.Null(remote.Branches[Branch]);
        Assert.Single(remote.Commits);
        using var local = new Repository(machine.Store.Directory);
        Assert.Null(local.Branches[Branch]);
        Assert.Null(local.Branches[$"origin/{Branch}"]);
        Assert.False(File.Exists(machine.Store.DefaultMachineIdFile));
    }

    [Fact]
    public void Sync_WithHealthSyncAndAFailingRemote_ReportsTheErrorWithoutThrowing()
    {
        var machine = NewMachine(remote: new Uri(Path.Combine(_root, "missing")).AbsoluteUri);
        machine.Store.Save(Page, _schema, "return \"{}\";");
        Record(machine, 3, filled: true);

        var failure = Capture(() => machine.Store.Sync(machine.Health));

        Assert.Null(failure);
        Assert.NotNull(machine.Store.LastSyncError);
        Assert.Equal(ScriptHealthStatus.Healthy, Assert.Single(Assert.Single(machine.Health.GetReport(machine.Store).Hosts).Scripts).Status);
    }

    [Fact]
    public void Sync_WithHealthSync_KeepsTheScriptBranchFreeOfHealthFiles()
    {
        var machine = NewMachine();
        machine.Store.Save(Page, _schema, "return \"{}\";");
        Record(machine, 3, filled: true);

        machine.Store.Sync(machine.Health);

        using var remote = new Repository(_remote);
        Assert.Empty(remote.Branches[Branch].Tip.Parents);
        var scriptBranch = remote.Branches.Single(branch => branch.FriendlyName != Branch);
        Assert.DoesNotContain(scriptBranch.Tip.Tree, entry => entry.Name.Contains("health", StringComparison.Ordinal));
    }

    private int HealthCommits()
    {
        using var repository = new Repository(_remote);
        return repository.Branches[Branch]?.Commits.Count() ?? 0;
    }

    private static Exception? Capture(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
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
