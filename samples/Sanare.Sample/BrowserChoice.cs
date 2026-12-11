using Sanare.Core.Browser;
using Sanare.Core.Throttling;

namespace Sanare.Sample;

/// <summary>Turns <c>--browser</c>, <c>--headed</c> and the rate limit flags into a launched browser.</summary>
internal static class BrowserChoice
{
    /// <summary>
    /// Returns whether <c>--browser</c>, or without it <c>SANARE_BROWSER</c>, names a backend or an order that a failing page must
    /// stay on. A challenged page is only retried on the next backend when the choice is left to <c>auto</c>, or is an order that
    /// starts with <c>lightpanda</c> and names a backend to escalate to (such as <c>lightpanda,cloakbrowser,scrapling,camoufox</c>).
    /// </summary>
    public static bool IsExplicit(CommandLine command) =>
        !BrowserLauncher.IsAutomatic(command.Value("--browser") ?? Environment.GetEnvironmentVariable(BrowserLauncher.BackendVariable))
        && !(Order(command) is [BrowserBackend.Lightpanda, _, ..]);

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
                "LIGHTPANDA" => BrowserBackend.Lightpanda,
                _ => throw new UsageException($"Unknown browser '{name}'; use auto or a comma-separated list of cloakbrowser, scrapling, camoufox, lightpanda and external."),
            };
            if (!order.Contains(backend))
            {
                order.Add(backend);
            }
        }

        return order.Count > 0 ? order : throw new UsageException("--browser names no backend.");
    }

    /// <summary>
    /// Returns custom pacing and backoff when any rate limit flag is set, or <paramref name="defaults"/> (the library
    /// defaults when <see langword="null"/>) otherwise; <see langword="null"/> when no flag is set and no defaults are given.
    /// </summary>
    public static RateLimitOptions? RateLimits(CommandLine command, RateLimitOptions? defaults = null)
    {
        var minDelay = command.Seconds("--min-delay");
        var jitter = command.Seconds("--jitter");
        var backoff = command.Seconds("--backoff");
        var maxBackoff = command.Seconds("--max-backoff");
        var maxRetries = command.Int("--max-retries");
        if (defaults is null && minDelay is null && jitter is null && backoff is null && maxBackoff is null && maxRetries is null)
        {
            return null;
        }

        defaults ??= RateLimitOptions.Default;
        var limits = defaults with
        {
            MinDelay = minDelay ?? defaults.MinDelay,
            Jitter = jitter ?? defaults.Jitter,
            BackoffBase = backoff ?? defaults.BackoffBase,
            MaxBackoff = maxBackoff ?? defaults.MaxBackoff,
            MaxRetries = maxRetries ?? defaults.MaxRetries,
        };
        return limits.MaxBackoff >= limits.BackoffBase
            ? limits
            : throw new UsageException($"--max-backoff ({limits.MaxBackoff.TotalSeconds}s) must be at least --backoff ({limits.BackoffBase.TotalSeconds}s).");
    }

    /// <summary>Launches the first backend that starts, keeping the library's retry of a taken CloakBrowser seat.</summary>
    public static Task<IBrowserSession> LaunchAsync(CommandLine command, CancellationToken cancellationToken) =>
        LaunchAsync(command, Limiter(command), cancellationToken);

    /// <summary>Launches the first backend that starts, pacing it with <paramref name="limiter"/> (the library defaults when <see langword="null"/>).</summary>
    public static async Task<IBrowserSession> LaunchAsync(CommandLine command, HostRateLimiter? limiter, CancellationToken cancellationToken) =>
        await BrowserLauncher.LaunchAsync(Order(command), !command.Flag("--headed"), limiter, cancellationToken);

    /// <summary>Returns a limiter for custom pacing, or <see langword="null"/> for the library defaults.</summary>
    public static HostRateLimiter? Limiter(CommandLine command) =>
        RateLimits(command) is { } limits ? new HostRateLimiter(limits) : null;

    public static BrowserBackend BackendOf(IBrowserSession session) => BrowserLauncher.BackendOf(session);
}
