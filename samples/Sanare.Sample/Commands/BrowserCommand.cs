using Sanare.Core.Browser;

namespace Sanare.Sample.Commands;

internal static class BrowserCommand
{
    public static readonly SampleCommand Command = new(
        "browser",
        "Pick a browser backend and see which one launched and why the others were skipped.",
        """
        browser [--browser auto|cloakbrowser|scrapling|camoufox|external[,...]] [--headed] [--min-delay <s>] [--jitter <s>]
          --browser  backends to try in order; default SANARE_BROWSER, else auto (cloakbrowser, scrapling, camoufox)
          --headed   show the browser window; ignored by the external backend
        Launches only the browser and prints its endpoint; no model is called.
        """,
        ["--browser", "--min-delay", "--jitter"],
        ["--headed", "--help"],
        RunAsync);

    private static async Task<int> RunAsync(CommandLine command, CancellationToken cancellationToken)
    {
        var order = BrowserChoice.Order(command);
        var limits = BrowserChoice.RateLimits(command);
        Console.WriteLine($"Order: {string.Join(" > ", order)} (SANARE_BROWSER={Environment.GetEnvironmentVariable(BrowserLauncher.BackendVariable) ?? "unset"})");
        Console.WriteLine(limits is null ? "Rate limits: library defaults" : $"Rate limits: {limits}");

        IBrowserSession session;
        BrowserBackend launched;
        if (limits is null)
        {
            session = await BrowserLauncher.LaunchAsync(order, !command.Flag("--headed"), cancellationToken);
            launched = BrowserChoice.BackendOf(session);
        }
        else
        {
            (session, launched) = await BrowserChoice.LaunchEachAsync(order, !command.Flag("--headed"), limits, Console.WriteLine, cancellationToken);
        }

        await using var browser = session;
        Console.WriteLine($"\nLaunched {launched}: {browser.GetType().Name}, {browser.Protocol}, {browser.Endpoint}");
        var untried = order.SkipWhile(backend => backend != launched).Skip(1).ToList();
        if (untried.Count > 0)
        {
            Console.WriteLine($"Not tried because {launched} started: {string.Join(", ", untried)}");
        }

        Console.WriteLine(browser.Protocol == BrowserProtocol.Cdp
            ? "Scripted extraction works with this browser."
            : "Scripted extraction needs a CDP browser; this one speaks WebDriver BiDi, so only the agent command can drive it.");
        return 0;
    }
}
