using Sanare.Core.Browser;
using Sanare.Core.Throttling;

namespace Sanare.Sample;

/// <summary>Turns <c>--browser</c>, <c>--headed</c> and the rate limit flags into a launched browser.</summary>
internal static class BrowserChoice
{
    public static IReadOnlyList<BrowserBackend> Order(CommandLine command)
    {
        if (command.Value("--browser") is not { } text)
        {
            return BrowserLauncher.OrderFromEnvironment();
        }

        if (text.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return BrowserLauncher.DefaultOrder;
        }

        var order = new List<BrowserBackend>();
        foreach (var name in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var backend = name.ToUpperInvariant() switch
            {
                "CLOAKBROWSER" or "CLOAK" => BrowserBackend.CloakBrowser,
                "SCRAPLING" => BrowserBackend.Scrapling,
                "CAMOUFOX" => BrowserBackend.Camoufox,
                "EXTERNAL" => BrowserBackend.External,
                _ => throw new UsageException($"Unknown browser '{name}'; use auto or a comma-separated list of cloakbrowser, scrapling, camoufox and external."),
            };
            if (!order.Contains(backend))
            {
                order.Add(backend);
            }
        }

        return order.Count > 0 ? order : throw new UsageException("--browser names no backend.");
    }

    /// <summary>Returns custom pacing when any rate limit flag is set, or <see langword="null"/> for the library defaults.</summary>
    public static RateLimitOptions? RateLimits(CommandLine command)
    {
        var minDelay = command.Seconds("--min-delay");
        var jitter = command.Seconds("--jitter");
        if (minDelay is null && jitter is null)
        {
            return null;
        }

        var defaults = RateLimitOptions.Default;
        return defaults with
        {
            MinDelay = minDelay ?? defaults.MinDelay,
            Jitter = jitter ?? defaults.Jitter,
        };
    }

    /// <summary>
    /// Launches the first backend that starts, keeping the library's retry of a taken CloakBrowser seat. With custom
    /// <paramref name="limits"/> each backend is launched directly so the limiter can be handed to it.
    /// </summary>
    public static async Task<IBrowserSession> LaunchAsync(CommandLine command, CancellationToken cancellationToken) =>
        RateLimits(command) is { } limits
            ? (await LaunchEachAsync(Order(command), !command.Flag("--headed"), limits, Console.WriteLine, cancellationToken)).Session
            : await BrowserLauncher.LaunchAsync(Order(command), !command.Flag("--headed"), cancellationToken);

    public static BrowserBackend BackendOf(IBrowserSession session) => session switch
    {
        CloakBrowserSession => BrowserBackend.CloakBrowser,
        ScraplingBrowserSession => BrowserBackend.Scrapling,
        CamoufoxBrowserSession => BrowserBackend.Camoufox,
        _ => BrowserBackend.External,
    };

    /// <summary>Tries each backend in turn, reporting why a backend was skipped or failed, and returns the first that starts.</summary>
    /// <exception cref="AggregateException">No backend could be launched; holds each backend's failure.</exception>
    public static async Task<(IBrowserSession Session, BrowserBackend Backend)> LaunchEachAsync(
        IReadOnlyList<BrowserBackend> order,
        bool headless,
        RateLimitOptions? limits,
        Action<string> report,
        CancellationToken cancellationToken)
    {
        var limiter = limits is null ? null : new HostRateLimiter(limits);
        var failures = new List<Exception>();
        foreach (var backend in order)
        {
            if (SkipReason(backend) is { } reason)
            {
                report($"  {backend}: skipped, {reason}");
                failures.Add(new InvalidOperationException($"{backend} skipped: {reason}"));
                continue;
            }

            try
            {
                var session = await LaunchAsync(backend, headless, limiter, cancellationToken).ConfigureAwait(false);
                report($"  {backend}: launched");
                return (session, backend);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                report($"  {backend}: failed, {exception.Message}");
                failures.Add(new InvalidOperationException($"{backend} failed: {exception.Message}", exception));
            }
        }

        throw new AggregateException($"No browser backend could be launched (tried {string.Join(", ", order)}).", failures);
    }

    private static async Task<IBrowserSession> LaunchAsync(BrowserBackend backend, bool headless, HostRateLimiter? limiter, CancellationToken cancellationToken)
    {
        if (limiter is null)
        {
            return await BrowserLauncher.LaunchAsync(backend, headless, cancellationToken).ConfigureAwait(false);
        }

        return backend switch
        {
            BrowserBackend.CloakBrowser => await CloakBrowserSession.LaunchAsync(headless, limiter, cancellationToken).ConfigureAwait(false),
            BrowserBackend.Scrapling => await ScraplingBrowserSession.LaunchAsync(headless, rateLimiter: limiter, cancellationToken: cancellationToken).ConfigureAwait(false),
            BrowserBackend.Camoufox => await CamoufoxBrowserSession.LaunchAsync(headless, limiter, cancellationToken).ConfigureAwait(false),
            _ => await BrowserLauncher.LaunchAsync(backend, headless, cancellationToken).ConfigureAwait(false),
        };
    }

    private static string? SkipReason(BrowserBackend backend) => backend switch
    {
        BrowserBackend.CloakBrowser when string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(BrowserLauncher.CloakBrowserLicenseVariable))
            => $"{BrowserLauncher.CloakBrowserLicenseVariable} is not set",
        BrowserBackend.External when string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ExternalBrowserSession.EndpointVariable))
            => $"{ExternalBrowserSession.EndpointVariable} is not set",
        _ => null,
    };
}
