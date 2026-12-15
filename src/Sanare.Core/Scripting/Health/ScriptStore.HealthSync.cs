using LibGit2Sharp;

namespace Sanare.Core.Scripting;

public sealed partial class ScriptStore
{
    /// <summary>The orphan branch on the remote that carries the health files; it never shares history with the scripts.</summary>
    public const string HealthBranch = "sanare-health";

    private const string HealthFolder = "health";
    private const string HealthSuffix = ".health.json";

    /// <summary>
    /// Gets whether <see cref="Sync()"/> also shares health, off by default. When on, each machine commits its own health files to the
    /// orphan <see cref="HealthBranch"/> as <c>health/&lt;machine-id&gt;/&lt;script-file&gt;.health.json</c> and pushes it, never touching the
    /// script branch, and <see cref="ScriptHealthStore.GetReport"/> judges each script on the union of the machines' observations.
    /// With it off, <see cref="Sync()"/> does exactly what it did before and creates no extra commit or branch.
    /// </summary>
    public bool SyncHealth { get; init; }

    /// <summary>Gets the file holding this machine's id for health sync: a GUID created on the first health sync, next to the script repository and outside it (<c>.sanare/machine-id</c> for the default store).</summary>
    public string DefaultMachineIdFile => Sibling("machine-id", ".machine-id");

    // The raw health files of the other machines as of the last health sync, by script file name; empty while SyncHealth is off.
    internal IReadOnlyDictionary<string, IReadOnlyList<string>> ReadPeerHealth()
    {
        var peers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (SyncHealth)
        {
            lock (_gate)
            {
                TryCollectPeerHealth(peers);
            }
        }

        return peers.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value, StringComparer.Ordinal);
    }

    private void TryCollectPeerHealth(Dictionary<string, List<string>> peers)
    {
        try
        {
            if (!Repository.IsValid(Directory))
            {
                return;
            }

            using var repository = new Repository(Directory);
            CollectPeerHealth(repository, ReadMachineId(), peers);
        }
        catch (Exception exception) when (exception is LibGit2SharpException or IOException or UnauthorizedAccessException)
        {
            // An unreadable branch counts as no peers, so the report falls back to this machine's own health.
            peers.Clear();
        }
    }

    private static void CollectPeerHealth(Repository repository, string? ownMachine, Dictionary<string, List<string>> peers)
    {
        if (repository.Branches[HealthBranch]?.Tip?[HealthFolder]?.Target is not Tree machines)
        {
            return;
        }

        var healthFiles = machines
            .Where(machine => machine.Target is Tree && machine.Name != ownMachine)
            .SelectMany(machine => (Tree)machine.Target)
            .Where(entry => entry.Target is Blob && entry.Name.EndsWith(HealthSuffix, StringComparison.Ordinal));

        foreach (var entry in healthFiles)
        {
            var script = entry.Name[..^HealthSuffix.Length];
            if (!peers.TryGetValue(script, out var texts))
            {
                peers[script] = texts = [];
            }

            texts.Add(((Blob)entry.Target).GetContentText());
        }
    }

    // Called under the write lock after the script branch was brought up to date. Never throws: a failure goes to LastSyncError.
    private void SyncHealthBranch(Repository repository, ScriptHealthStore health)
    {
        try
        {
            EnsureRemote(repository);
            var machine = MachineId();
            var remoteTip = repository.Branches[$"{RemoteName}/{HealthBranch}"]?.Tip;
            var baseline = remoteTip ?? repository.Branches[HealthBranch]?.Tip;

            var tree = BuildHealthTree(repository, health, baseline, machine);
            var tip = CommitHealthTree(repository, tree, baseline, machine);
            if (tip is null)
            {
                return;
            }

            repository.Refs.Add($"refs/heads/{HealthBranch}", tip.Id, allowOverwrite: true);
            if (remoteTip?.Sha != tip.Sha)
            {
                PushHealthBranch(repository);
            }
        }
        catch (Exception exception) when (exception is LibGit2SharpException or IOException or UnauthorizedAccessException)
        {
            LastSyncError = exception.Message;
        }
    }

    // Replacing this machine's whole folder drops the files of pruned scripts; other machines' folders are carried over untouched.
    private Tree BuildHealthTree(Repository repository, ScriptHealthStore health, Commit? baseline, string machine)
    {
        var definition = baseline is null ? new TreeDefinition() : TreeDefinition.From(baseline);
        var folder = $"{HealthFolder}/{machine}";
        definition.Remove(folder);
        var healthPaths = ReadMetadata(repository)
            .Select(entry => (entry.ScriptName, Path: health.PathFor(entry.ScriptName)))
            .Where(script => File.Exists(script.Path));

        foreach (var (script, path) in healthPaths)
        {
            using var stream = File.OpenRead(path);
            definition.Add($"{folder}/{script}{HealthSuffix}", repository.ObjectDatabase.CreateBlob(stream), Mode.NonExecutableFile);
        }

        return repository.ObjectDatabase.CreateTree(definition);
    }

    private Commit? CommitHealthTree(Repository repository, Tree tree, Commit? baseline, string machine)
    {
        if (baseline is null ? tree.Count == 0 : tree.Sha == baseline.Tree.Sha)
        {
            return baseline;
        }

        var signature = Signature();
        return repository.ObjectDatabase.CreateCommit(
            signature,
            signature,
            $"Sync health of machine {machine}",
            tree,
            baseline is null ? [] : [baseline],
            prettifyMessage: false);
    }

    private void PushHealthBranch(Repository repository)
    {
        var options = new PushOptions { OnPushStatusError = error => LastSyncError = error.Message };
        repository.Network.Push(repository.Network.Remotes[RemoteName], $"refs/heads/{HealthBranch}:refs/heads/{HealthBranch}", options);
    }

    private string? ReadMachineId() =>
        File.Exists(DefaultMachineIdFile) && Guid.TryParse(File.ReadAllText(DefaultMachineIdFile).Trim(), out var id) ? id.ToString("D") : null;

    private string MachineId()
    {
        if (ReadMachineId() is { } existing)
        {
            return existing;
        }

        var created = Guid.NewGuid().ToString("D");
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(DefaultMachineIdFile)!);
        File.WriteAllText(DefaultMachineIdFile, created);
        return created;
    }
}
