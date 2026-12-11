using System.Text.Json;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Tests.Stealth;
using Sanare.Core.Throttling;

namespace Sanare.Core.Tests.Integration.Stealth;

/// <summary>
/// Visits public fingerprint and antibot pages with every installed backend and writes the verdicts. It needs the
/// network and real browsers, so it only runs when <c>SANARE_STEALTH_CHECKS=1</c>; the weekly <c>stealth</c> workflow
/// compares the output with the previous run. A failing page is a result, not a test failure.
/// </summary>
[Collection(CloakBrowserCollection.Name)]
[Trait("Category", "Stealth")]
public class StealthChecks
{
    public const string EnabledVariable = "SANARE_STEALTH_CHECKS";

    public const string OutputVariable = "SANARE_STEALTH_OUTPUT";

    private static readonly TimeSpan VisitTimeout = TimeSpan.FromMinutes(2);

    private static readonly RateLimitOptions Polite = new()
    {
        MinDelay = TimeSpan.FromSeconds(5),
        Jitter = TimeSpan.FromSeconds(2),
        BackoffBase = TimeSpan.FromSeconds(15),
        MaxBackoff = TimeSpan.FromSeconds(60),
        MaxHold = TimeSpan.FromMinutes(2),
    };

    [Fact]
    public async Task VisitsEachInstalledBackendOncePerPageAndWritesTheVerdicts()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable(EnabledVariable) == "1", $"{EnabledVariable} is not 1.");
        var ct = TestContext.Current.CancellationToken;
        var root = RepositoryRoot();
        var started = DateTimeOffset.UtcNow;

        var results = new List<BackendResult>();
        foreach (var backend in new[] { BrowserBackend.CloakBrowser, BrowserBackend.Scrapling, BrowserBackend.Camoufox })
        {
            try
            {
                results.Add(await CheckAsync(backend, root, ct));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                results.Add(new BackendResult(backend.ToString(), new Dictionary<string, string>(), $"failed: {exception.Message}", []));
            }
        }

        var output = Environment.GetEnvironmentVariable(OutputVariable) is { Length: > 0 } custom ? custom : Path.Combine(root, ".a", "stealth");
        Directory.CreateDirectory(output);
        await File.WriteAllTextAsync(Path.Combine(output, "stealth.json"), StealthReport.Json(started, results), ct);
        await File.WriteAllTextAsync(Path.Combine(output, "stealth.md"), StealthReport.Markdown(started, results), ct);

        Assert.Contains(results, backend => backend.Skipped is null);
    }

    private static async Task<BackendResult> CheckAsync(BrowserBackend backend, string root, CancellationToken ct)
    {
        var pins = PinsOf(backend, root);
        if (backend == BrowserBackend.CloakBrowser && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(BrowserLauncher.CloakBrowserLicenseVariable)))
        {
            return new BackendResult(backend.ToString(), pins, $"{BrowserLauncher.CloakBrowserLicenseVariable} is not set.", []);
        }

        var limiter = new HostRateLimiter(Polite);
        IBrowserSession session;
        try
        {
            session = backend switch
            {
                BrowserBackend.CloakBrowser => await CloakBrowserSession.LaunchAsync(rateLimiter: limiter, cancellationToken: ct),
                BrowserBackend.Scrapling => await ScraplingBrowserSession.LaunchAsync(rateLimiter: limiter, cancellationToken: ct),
                _ => await CamoufoxBrowserSession.LaunchAsync(rateLimiter: limiter, cancellationToken: ct),
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new BackendResult(backend.ToString(), pins, $"could not launch: {exception.Message}", []);
        }

        await using (session)
        {
            if (session is CloakBrowserSession cloak)
            {
                pins["Chromium"] = cloak.BrowserVersion;
            }

            var runner = new PlaywrightScriptRunner(session, TextChallengeDetector.Default);
            var pages = new List<PageResult>();
            foreach (var page in StealthVerdicts.Pages)
            {
                // A challenge page pauses its host, and the next page on the same host would otherwise be answered with a local 429.
                await limiter.WaitForCooldownAsync(page.Url, ct);
                pages.Add(await VisitAsync(runner, page, ct));
            }

            return new BackendResult(backend.ToString(), pins, null, pages);
        }
    }

    private static async Task<PageResult> VisitAsync(PlaywrightScriptRunner runner, StealthPage page, CancellationToken ct)
    {
        PageVerdict verdict;
        try
        {
            var data = await runner.RunAsync(StealthScript.For(page), page.Url, SchemaJson.Parse(StealthScript.Schema), VisitTimeout, ct);
            verdict = page.Judge(new PageSnapshot(Read(data, "title"), Read(data, "text"), Read(data, "html")));
        }
        catch (ScriptBrokenException exception) when (exception.Failure == ScriptFailure.Throttled)
        {
            verdict = StealthVerdicts.Blocked(exception.Challenged, exception.Message);
        }
        catch (ScriptBrokenException exception)
        {
            verdict = StealthVerdicts.Unreadable($"{exception.Failure}: {exception.Message}");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            verdict = StealthVerdicts.Unreadable($"{exception.GetType().Name}: {exception.Message}");
        }

        return new PageResult(page.Id, page.Url, verdict.Outcome, verdict.Detail);
    }

    private static string Read(JsonElement data, string name) => data.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";

    private static Dictionary<string, string> PinsOf(BrowserBackend backend, string root)
    {
        var tooling = Path.Combine(root, "src", "Sanare.Core", "Browser", "Tooling");
        var pins = new Dictionary<string, string>();
        switch (backend)
        {
            case BrowserBackend.CloakBrowser:
                Add("CloakBrowser (NuGet)", StealthPins.FromPackageProps(File.ReadAllText(Path.Combine(root, "Directory.Packages.props")), "CloakBrowser"));
                break;
            case BrowserBackend.Scrapling:
                var scrapling = File.ReadAllText(Path.Combine(tooling, "scrapling", "requirements.txt"));
                Add("scrapling", StealthPins.FromRequirements(scrapling, "scrapling"));
                Add("patchright", StealthPins.FromRequirements(scrapling, "patchright"));
                break;
            default:
                Add("camoufox", StealthPins.FromRequirements(File.ReadAllText(Path.Combine(tooling, "camoufox", "requirements.txt")), "camoufox"));
                break;
        }

        return pins;

        void Add(string name, string? version)
        {
            if (version is not null)
            {
                pins[name] = version;
            }
        }
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Sanare.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Sanare.slnx was not found above the test output.");
    }
}
