using Sanare.Core.Browser;

namespace Sanare.Sample.Commands;

internal static class ToolsCommand
{
    public static readonly SampleCommand Command = new(
        "tools",
        "Install or update the browser tooling ahead of time, so the first launch does not wait for it.",
        """
        tools [install]
          install  install or update Scrapling, Camoufox and agent-browser in parallel (the default); a tool that is current is left alone
        Prints where each tool lives. Needs no browser, no model and no license key; Python 3.10+ and pnpm must be on PATH.
        """,
        [],
        ["--help"],
        RunAsync);

    private static async Task<int> RunAsync(CommandLine command, CancellationToken cancellationToken)
    {
        if (command.Positionals.Count > 0 && command.Positionals[0] != "install")
        {
            throw new UsageException($"Unknown tools action '{command.Positionals[0]}'; use install.");
        }

        Console.WriteLine($"Tools directory {BrowserTooling.ToolsDirectory}");
        try
        {
            await BrowserTooling.EnsureAllAsync(cancellationToken);
        }
        catch (AggregateException failure)
        {
            foreach (var error in failure.InnerExceptions)
            {
                Console.Error.WriteLine(error.Message);
            }

            return 1;
        }

        Console.WriteLine($"Scrapling     {await BrowserTooling.EnsureScraplingAsync(cancellationToken)}");
        Console.WriteLine($"Camoufox      {await BrowserTooling.EnsureCamoufoxAsync(cancellationToken)}");
        Console.WriteLine($"agent-browser {await BrowserTooling.EnsureAgentBrowserAsync(cancellationToken)}");
        return 0;
    }
}
