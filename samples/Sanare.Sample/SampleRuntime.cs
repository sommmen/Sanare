using System.Text.Json;
using Sanare.Core.Agents;
using Sanare.Core.Browser;
using Sanare.Core.Scripting;
using Sanare.Core.Throttling;

namespace Sanare.Sample;

/// <summary>Everything a scripted extraction needs, built from the shared command line options.</summary>
internal sealed class SampleRuntime : IAsyncDisposable
{
    private readonly IBrowserSession? _browser;
    private readonly BrowserPool? _pool;
    private readonly CopilotAgentFactory _agents;
    private readonly IScriptRunner _runner;
    private readonly ExtractionScriptAuthor _author;
    private readonly CommandLine _command;

    private SampleRuntime(IBrowserSession browser, CommandLine command, HostRateLimiter? limiter)
        : this(
            command,
            browser,
            pool: null,
            BrowserChoice.IsExplicit(command)
                ? new PlaywrightScriptRunner(browser, TextChallengeDetector.Default, limiter)
                : EscalatingScriptRunner.For(browser, BrowserChoice.Order(command), !command.Flag("--headed"), limiter, TextChallengeDetector.Default),
            (agents, runner) => new ExtractionScriptAuthor(agents, browser, runner))
    {
    }

    private SampleRuntime(BrowserPool pool, CommandLine command)
        : this(
            command,
            browser: null,
            pool,
            BrowserChoice.IsExplicit(command)
                ? new PinnedPoolRunner(pool, TextChallengeDetector.Default)
                : pool.CreateRunner(TextChallengeDetector.Default),
            (agents, _) => new ExtractionScriptAuthor(agents, pool, sessions: null, TextChallengeDetector.Default))
    {
    }

    private SampleRuntime(
        CommandLine command,
        IBrowserSession? browser,
        BrowserPool? pool,
        IScriptRunner runner,
        Func<CopilotAgentFactory, IScriptRunner, ExtractionScriptAuthor> createAuthor)
    {
        _browser = browser;
        _pool = pool;
        Options = OmniRouteOptions.FromEnvironment();
        _agents = new CopilotAgentFactory(Options);
        _runner = runner;
        _command = command;
        _author = createAuthor(_agents, runner);
        Store = new ScriptStore(command.Value("--store") ?? ScriptStore.DefaultDirectory, command.Value("--remote"));
        SessionDirectory = Store.DefaultSessionDirectory;
        Extractor = CreateExtractor(repair: !command.Flag("--no-repair"));
    }
    /// <summary>Creates another extractor over the same browser, agent and store, with the command's rewrite budget.</summary>
    public ScriptedExtractor CreateExtractor(bool repair)
    {
        var extractor = new ScriptedExtractor(_author, _runner, Store) { RepairBrokenScripts = repair, Pool = _pool };
        if (_command.Int("--max-rewrites") is { } maxRewrites)
        {
            extractor.RepairPolicy.MaxRewrites = maxRewrites;
        }

        if (RewriteWindow(_command) is { } window)
        {
            extractor.RepairPolicy.RewriteWindow = window;
        }

        return extractor;
    }

    public OmniRouteOptions Options { get; }

    /// <summary>Gets where the agent session transcripts of this process go; set once the runtime is built, for <see cref="Describe{T}"/>.</summary>
    public static string? SessionDirectory { get; private set; }

    public ScriptStore Store { get; }

    internal BrowserPool? Pool => _pool;

    internal IScriptRunner Runner => _runner;

    public ScriptedExtractor Extractor { get; }

    public static Task<SampleRuntime> CreateAsync(CommandLine command, CancellationToken cancellationToken)
    {
        Validate(command);
        return CreateAsync(command, BrowserChoice.Limiter(command), cancellationToken);
    }

    /// <summary>Builds the runtime with a browser paced by <paramref name="limiter"/>, which the caller keeps to read cooldowns from.</summary>
    public static Task<SampleRuntime> CreateAsync(CommandLine command, HostRateLimiter? limiter, CancellationToken cancellationToken) =>
        CreateAsync(command, limiter, poolFactory: null, cancellationToken);

    internal static async Task<SampleRuntime> CreateAsync(CommandLine command, HostRateLimiter? limiter, Func<BrowserPoolOptions, BrowserPool>? poolFactory, CancellationToken cancellationToken)
    {
        Validate(command);
        if (command.Flag("--reuse-browser"))
        {
            return CreatePooled(command, limiter, poolFactory);
        }

        var browser = await BrowserChoice.LaunchAsync(command, limiter, cancellationToken).ConfigureAwait(false);
        Console.WriteLine($"Browser: {browser.GetType().Name} ({browser.Protocol}) at {browser.Endpoint}");
        var runtime = new SampleRuntime(browser, command, limiter);
        Console.WriteLine($"Script store {runtime.Store.Directory} (a git repository: open it in VS Code or run git -C <dir> log --stat), agent sessions {runtime.Store.DefaultSessionDirectory}");
        return runtime;
    }

    private static SampleRuntime CreatePooled(CommandLine command, HostRateLimiter? limiter, Func<BrowserPoolOptions, BrowserPool>? poolFactory)
    {
        var options = new BrowserPoolOptions { Order = BrowserChoice.Order(command), Headless = !command.Flag("--headed"), RateLimiter = limiter };
        var pool = poolFactory?.Invoke(options) ?? new BrowserPool(options);
        Console.WriteLine($"Browser: pooled ({string.Join(", ", pool.Order)}), launched on first use and reused until idle");
        var runtime = new SampleRuntime(pool, command);
        Console.WriteLine($"Script store {runtime.Store.Directory} (a git repository: open it in VS Code or run git -C <dir> log --stat), agent sessions {runtime.Store.DefaultSessionDirectory}");
        return runtime;
    }

    private static void Validate(CommandLine command)
    {
        _ = command.Int("--max-rewrites");
        _ = RewriteWindow(command);
        _ = BrowserChoice.Order(command);
        _ = BrowserChoice.RateLimits(command);
    }

    private static TimeSpan? RewriteWindow(CommandLine command) =>
        command.Value("--rewrite-window") is { } window
            ? TimeSpan.TryParse(window, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed > TimeSpan.Zero
                ? parsed
                : throw new UsageException($"--rewrite-window must be a time span such as 12:00:00 or 2.00:00:00, not '{window}'.")
            : null;

    public static string Describe<T>(ScriptedExtraction<T> extraction, OmniRouteOptions options, TimeSpan? elapsed = null)
    {
        var commit = extraction.Script.Commit[..8];
        var time = elapsed is { } span ? $"{span.TotalSeconds:0.0}s" : null;
        var tokens = extraction.Usage?.TotalTokenCount is { } total ? $"{total} tokens" : null;
        var served = extraction.Backend is { } backend ? $"served by {backend}" : null;
        var session = extraction.SessionId is { } id ? $"session {(SessionDirectory is { } folder ? Path.Combine(folder, id + ".jsonl") : id)}" : null;
        var details = string.Join(", ", new[] { time, tokens, served, session }.Where(part => part is not null));
        details = details.Length > 0 ? $" ({details})" : string.Empty;
        return extraction.Source switch
        {
            ExtractionSource.StoredScript => $"stored script {commit}, no model call{details}",
            ExtractionSource.Authored => $"authored by '{options.Model}' as {Path.GetFileName(extraction.Script.Path)}, committed {commit}{details}",
            _ => $"repaired after {extraction.Breakage?.Failure}, committed {commit}{details}",
        };
    }

    public static string DescribeHealth(ScriptHealth health) =>
        health.Reasons.Count == 0 ? $"health {health.Status}" : $"health {health.Status}: {string.Join("; ", health.Reasons)}";

    public static void PrintJson(JsonElement data) =>
        Console.WriteLine(JsonSerializer.Serialize(data, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }));

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _runner.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await _agents.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                if (_browser is not null)
                {
                    await _browser.DisposeAsync().ConfigureAwait(false);
                }

                if (_pool is not null)
                {
                    await _pool.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }
}
