using Sanare.Core.Scripting;

namespace Sanare.Sample.Commands;

internal static class StoreCommand
{
    public static readonly SampleCommand Command = new(
        "store",
        "Maintain a script store: sync it with a remote, prune scripts nobody has used for a while and report their health.",
        """
        store sync [--store <dir>] [--remote <git url or path>] [--sync-health] [--health <dir>]
        store prune <days> [--sessions] [--store <dir>] [--health <dir>] [--remote <git url or path>]
        store health [--store <dir>] [--health <dir>] [--remote <git url or path>] [--sync-health] [--fail-on-decay]
          sync   merge what the remote has and push what it lacks; a failure is reported, never thrown
          prune  remove scripts last verified (or authored) more than <days> days ago, in one commit, and their health files;
                 with --sessions also delete agent session transcripts that started more than <days> days ago
          health print, per host, how many scripts are Healthy, Degraded or Decayed with the reasons; a script with no health yet is listed as such
          --health         the folder of health files, default a sibling of the store (.sanare/health for the default store)
          --sync-health    with sync or health --remote: also share health through the orphan branch sanare-health of the remote, one file per machine
                           (id in .sanare/machine-id), and report each script on the union of the machines; off by default, see docs/extraction-health.md
          --fail-on-decay  with health: exit non-zero when any script is Decayed, see docs/extraction-health.md
        Needs no browser and no model. The other commands accept --store and --remote too, to share scripts through a remote.
        """,
        ["--store", "--health", "--remote"],
        ["--sessions", "--help", "--fail-on-decay", "--sync-health"],
        RunAsync);

    private static Task<int> RunAsync(CommandLine command, CancellationToken cancellationToken)
    {
        var action = command.Positionals.Count > 0 ? command.Positionals[0] : throw new UsageException("store needs an action: sync, prune or health.");
        var store = new ScriptStore(command.Value("--store") ?? ScriptStore.DefaultDirectory, command.Value("--remote")) { SyncHealth = command.Flag("--sync-health") };
        Console.WriteLine($"Script store {store.Directory}{(command.Value("--remote") is { } remote ? $" with remote {remote}" : ", no remote")}");

        switch (action)
        {
            case "sync":
                return Task.FromResult(Sync(command, store));
            case "prune":
                var days = command.Positionals.Count > 1 && double.TryParse(command.Positionals[1], System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed >= 0
                    ? parsed
                    : throw new UsageException("store prune needs the number of unused days, such as 30.");
                var removed = store.Prune(TimeSpan.FromDays(days), HealthStore(command, store));
                Console.WriteLine($"Pruned {removed} script{(removed == 1 ? string.Empty : "s")} unused for more than {days} days.");
                if (command.Flag("--sessions"))
                {
                    var sessions = new SessionLog(store.DefaultSessionDirectory).Prune(TimeSpan.FromDays(days));
                    Console.WriteLine($"Deleted {sessions} agent session transcript{(sessions == 1 ? string.Empty : "s")} older than {days} days from {store.DefaultSessionDirectory}.");
                }

                return Task.FromResult(0);
            case "health":
                return Task.FromResult(Health(command, store));
            default:
                throw new UsageException($"Unknown store action '{action}'; use sync, prune or health.");
        }
    }

    private static int Sync(CommandLine command, ScriptStore store)
    {
        store.Sync(HealthStore(command, store));
        if (store.LastSyncError is { } error)
        {
            Console.WriteLine($"Sync failed: {error}");
            return 1;
        }

        Console.WriteLine(store.SyncHealth && command.Value("--remote") is not null ? "Synced scripts and health." : "Synced.");
        return 0;
    }

    private static ScriptHealthStore HealthStore(CommandLine command, ScriptStore store) =>
        new(command.Value("--health") ?? store.DefaultHealthDirectory);

    private static int Health(CommandLine command, ScriptStore store)
    {
        var health = HealthStore(command, store);
        if (command.Value("--remote") is not null)
        {
            store.Sync(health);
            if (store.LastSyncError is { } error)
            {
                Console.WriteLine($"Sync failed, reporting the local scripts: {error}");
            }
        }

        Console.WriteLine($"Health files {health.Directory}");
        var report = health.GetReport(store);
        Console.WriteLine(HealthReportText.Render(report));
        return command.Flag("--fail-on-decay") && report.HasDecay ? 1 : 0;
    }
}
