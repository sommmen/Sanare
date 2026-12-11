using Sanare.Core.Scripting;

namespace Sanare.Sample.Commands;

internal static class StoreCommand
{
    public static readonly SampleCommand Command = new(
        "store",
        "Maintain a script store: sync it with a remote and prune scripts nobody has used for a while.",
        """
        store sync [--store <dir>] [--remote <git url or path>]
        store prune <days> [--sessions] [--store <dir>] [--remote <git url or path>]
          sync   merge what the remote has and push what it lacks; a failure is reported, never thrown
          prune  remove scripts last verified (or authored) more than <days> days ago, in one commit;
                 with --sessions also delete agent session transcripts that started more than <days> days ago
        Needs no browser and no model. The other commands accept --store and --remote too, to share scripts through a remote.
        """,
        ["--store", "--remote"],
        ["--sessions", "--help"],
        RunAsync);

    private static Task<int> RunAsync(CommandLine command, CancellationToken cancellationToken)
    {
        var action = command.Positionals.Count > 0 ? command.Positionals[0] : throw new UsageException("store needs an action: sync or prune.");
        var store = new ScriptStore(command.Value("--store") ?? ScriptStore.DefaultDirectory, command.Value("--remote"));
        Console.WriteLine($"Script store {store.Directory}{(command.Value("--remote") is { } remote ? $" with remote {remote}" : ", no remote")}");

        switch (action)
        {
            case "sync":
                store.Sync();
                Console.WriteLine(store.LastSyncError is { } error ? $"Sync failed: {error}" : "Synced.");
                return Task.FromResult(store.LastSyncError is null ? 0 : 1);
            case "prune":
                var days = command.Positionals.Count > 1 && double.TryParse(command.Positionals[1], System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed >= 0
                    ? parsed
                    : throw new UsageException("store prune needs the number of unused days, such as 30.");
                var removed = store.Prune(TimeSpan.FromDays(days));
                Console.WriteLine($"Pruned {removed} script{(removed == 1 ? string.Empty : "s")} unused for more than {days} days.");
                if (command.Flag("--sessions"))
                {
                    var sessions = new SessionLog(store.DefaultSessionDirectory).Prune(TimeSpan.FromDays(days));
                    Console.WriteLine($"Deleted {sessions} agent session transcript{(sessions == 1 ? string.Empty : "s")} older than {days} days from {store.DefaultSessionDirectory}.");
                }

                return Task.FromResult(0);
            default:
                throw new UsageException($"Unknown store action '{action}'; use sync or prune.");
        }
    }
}
