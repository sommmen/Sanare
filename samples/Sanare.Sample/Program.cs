using Sanare.Sample;
using Sanare.Sample.Commands;

SampleCommand[] commands =
[
    SingleCommand.Command,
    PagesCommand.Command,
    BatchCommand.Command,
    ScheduleCommand.Command,
    TemplateCommand.Command,
    ConfigureCommand.Command,
    PdfCommand.Command,
    CatalogCommand.Command,
    BrowserCommand.Command,
    AgentCommand.Command,
    StoreCommand.Command,
    ToolsCommand.Command,
];

if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
{
    PrintHelp();
    return 0;
}

var command = commands.FirstOrDefault(candidate => candidate.Name.Equals(args[0], StringComparison.OrdinalIgnoreCase));
var commandArgs = command is null ? args : args[1..];
command ??= SingleCommand.Command;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

try
{
    var parsed = command.Parse(commandArgs);
    if (parsed.Help)
    {
        Console.WriteLine(command.Usage);
        PrintCommonOptions(command);
        return 0;
    }

    return await command.RunAsync(parsed, cancellation.Token);
}
catch (UsageException exception)
{
    Console.Error.WriteLine($"{exception.Message}\n\n{command.Usage}\n\nRun with --help for the common options.");
    return 2;
}
catch (AggregateException exception) when (exception.InnerExceptions.Count > 0)
{
    Console.Error.WriteLine($"{exception.Message}");
    foreach (var failure in exception.InnerExceptions)
    {
        Console.Error.WriteLine($"  {failure.Message}");
    }

    return 1;
}
catch (ArgumentException exception) when (exception.ParamName == "template")
{
    Console.Error.WriteLine(exception.Message);
    return 2;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Cancelled.");
    return 130;
}

void PrintHelp()
{
    Console.WriteLine("Sanare samples: one sub-command per use case. Usage: Sanare.Sample <command> [arguments]\n");
    foreach (var sample in commands)
    {
        Console.WriteLine($"  {sample.Name,-9} {sample.Summary}");
    }

    Console.WriteLine("\nRun a command with --help for its options. Without a command name the arguments go to 'single'.");
    Console.WriteLine("Environment: SANARE_BROWSER, CLOAKBROWSER_LICENSE_KEY, SANARE_BROWSER_ENDPOINT, SANARE_MODEL_BASE_URL, SANARE_MODEL, OMNIROUTE_API_KEY (see DEVELOPMENT.md).");
}

void PrintCommonOptions(SampleCommand sample)
{
    if (!sample.ValueOptions.Contains("--max-rewrites"))
    {
        return;
    }

    Console.WriteLine("""

        Common options:
          --browser <list>         backends to try in order from cloakbrowser, scrapling, camoufox, external or auto (default SANARE_BROWSER)
          --headed                 show the browser window
          --store <dir>            script store folder, default .sanare/scripts
          --remote <url|path>      git remote the store syncs with before and after every write
          --no-repair              throw when a stored script breaks instead of letting the agent rewrite it
          --max-rewrites <n>       rewrites one script may have within --rewrite-window before a break is thrown, default 3
          --rewrite-window <span>  period the rewrite budget counts over, such as 12:00:00 or 2.00:00:00, default 1 day
          --min-delay <s>          minimum seconds between two requests to one host, default 2
          --jitter <s>             upper bound of the random delay added to every pause, default 1
          --backoff <s>            seconds the first block (429, 403, 5xx or a challenge page) pauses the host; doubles per block, default 5
          --max-backoff <s>        longest pause in seconds, which also caps a Retry-After, default 300
          --max-retries <n>        retries of one page after a block, default 4 (the catalog command retries per page; the browser throttle retries BrowserThrottle.GotoAsync)
        """);
}
