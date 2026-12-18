using System.Text;
using System.Text.Json;
using Sanare.Core.Extraction;

namespace Sanare.Core.Scripting;

/// <summary>What an authoring call knows about the fixtures of the script it writes.</summary>
/// <param name="Store">Where the fixtures are kept.</param>
/// <param name="ScriptFile">The script's file name in its <see cref="ScriptStore"/>.</param>
/// <param name="BrokenFixture">The <see cref="Fixture.ContentHash"/> of the page the previous script broke on, when it was captured.</param>
/// <param name="Red">Whether the previous script failed again on <paramref name="BrokenFixture"/> offline; <see langword="null"/> when that could not be tried.</param>
/// <param name="RedFailure">Why the previous script failed offline, when it did.</param>
internal sealed record FixtureContext(FixtureStore Store, string ScriptFile, string? BrokenFixture = null, bool? Red = null, string? RedFailure = null);

/// <summary>The fixture side of one authoring call: offline runs, captures and the baselines an accepted script earns.</summary>
internal sealed class AuthorFixtures(FixtureContext context, IScriptRunner runner, Uri url, JsonElement schema, ScriptInputs? inputs)
{
    internal const string RunOnFixtureToolName = "run_script_on_fixture";
    internal const string CaptureToolName = "capture_fixture";
    internal const string DiffToolName = "diff_against_baseline";

    private const string CaptureScript = "await Page.GotoAsync(Url);\nreturn \"{}\";";
    private const string DomNote = "The page is the DOM at the end of that run, so a script that interacts starts from that DOM when run offline.";

    private readonly Dictionary<(string Script, string Hash), string> _green = [];
    private bool _offlineUnsupported;

    private FixtureStore Store => context.Store;

    public bool OfflineUnsupported => _offlineUnsupported;

    public bool CanRunOffline => !_offlineUnsupported && Store.List(context.ScriptFile).Count > 0;

    /// <summary>Records the page of a live run, or <see langword="null"/> when there is none or it could not be stored.</summary>
    public string? Capture(string? html)
    {
        if (string.IsNullOrEmpty(html))
        {
            return null;
        }

        try
        {
            return Store.Capture(context.ScriptFile, url, html).ContentHash;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Gives the fixtures the accepted script returned data on their baseline, so they guard the next repair.</summary>
    public void Accepted(string script, string? acceptedFixture, JsonElement data)
    {
        try
        {
            if (acceptedFixture is not null)
            {
                Store.SetBaseline(context.ScriptFile, acceptedFixture, data.GetRawText());
            }

            foreach (var fixture in Store.List(context.ScriptFile).Where(fixture => fixture.Baseline is null))
            {
                if (_green.TryGetValue((script, fixture.ContentHash), out var output))
                {
                    Store.SetBaseline(context.ScriptFile, fixture.ContentHash, output);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best effort: the script is accepted either way, and the next capture of the page records its baseline.
        }
    }

    public string PromptSection(int maxLiveRuns)
    {
        var fixtures = Store.List(context.ScriptFile);
        var section = new StringBuilder(
            "\nCaptured pages (fixtures) of this script are kept. Iterate on them offline with run_script_on_fixture, run_script and diff_against_baseline, and use the live page only to submit_script. " +
            $"You have {maxLiveRuns} live runs in this session: submit_script, capture_fixture, a run_script when there are no fixtures each use one, and a submit's own extra page and alternate-input checks are part of it; once they are spent a live run is refused.\n");
        if (context.BrokenFixture is { } broken)
        {
            section.Append($"Fixture {broken} is the page the previous script broke on. ");
            section.Append(context.Red switch
            {
                true => $"The previous script fails on it offline too ({context.RedFailure}), so a draft that returns correct data on it fixes the break.\n",
                false => "The previous script does not fail on it offline, so the failure may need the live site; check with run_script_on_fixture before you change anything.\n",
                null => "Whether the previous script fails on it offline is unknown; run_script_on_fixture shows it.\n",
            });
        }

        foreach (var fixture in fixtures)
        {
            section.Append($"- fixture {fixture.ContentHash}: {fixture.Url}, {(fixture.Baseline is null ? "no baseline" : "has the baseline of a working script")}{(fixture.Truncated ? ", truncated" : "")}\n");
        }

        return section.ToString();
    }

    /// <summary>Runs a draft on the fixtures; <see langword="null"/> when the runner cannot replay one, so the caller may run it live.</summary>
    public async Task<string?> RunAsync(string script, string? selector, CancellationToken cancellationToken)
    {
        var chosen = Choose(selector, out var rejection);
        if (chosen is null)
        {
            return rejection;
        }

        var lines = new List<string>();
        var (failed, blocked) = (0, 0);
        foreach (var fixture in chosen)
        {
            var (kind, line) = await RunOneAsync(script, fixture, withBaseline: false, cancellationToken).ConfigureAwait(false);
            if (kind == "unsupported")
            {
                _offlineUnsupported = true;
                return null;
            }

            failed += kind == "ok" ? 0 : 1;
            blocked += kind == "blocked" ? 1 : 0;
            lines.Add(line);
        }

        var head = blocked > 0
            ? ScriptBrokenException.FixtureNetworkBlockedMessage
            : failed > 0
                ? $"failed: the script failed on {failed} of {chosen.Count} fixtures"
                : $"ok: the script returned data on {chosen.Count} fixtures";
        return head + "\n" + string.Join('\n', lines);
    }

    public async Task<string> DiffAsync(string script, string? selector, CancellationToken cancellationToken)
    {
        var fixtures = Store.List(context.ScriptFile);
        var chosen = selector is null
            ? fixtures.Where(fixture => fixture.Pinned).Take(1).ToList()
            : Choose(selector, out _);
        if (chosen is not { Count: > 0 })
        {
            return selector is null
                ? "rejected: no fixture has a baseline yet; pass a fixture id and compare by eye, or submit a script."
                : $"rejected: no fixture '{selector}'. {Listing()}";
        }

        var (kind, line) = await RunOneAsync(script, chosen[0], withBaseline: true, cancellationToken).ConfigureAwait(false);
        if (kind == "unsupported")
        {
            _offlineUnsupported = true;
            return "failed: offline runs are not available with this browser; use run_script or submit_script.";
        }

        return kind == "ok" ? "ok: " + line : kind == "blocked" ? ScriptBrokenException.FixtureNetworkBlockedMessage + "\n" + line : "failed: " + line;
    }

    /// <summary>Loads the page once live and stores it as a fixture; the caller has already counted the run.</summary>
    public async Task<string> CaptureLiveAsync(CancellationToken cancellationToken)
    {
        string? html;
        try
        {
            var run = await runner.RunScriptAsync(CaptureScript, url, schema, inputs, timeout: null, cancellationToken).ConfigureAwait(false);
            html = run.PageHtml;
        }
        catch (ScriptBrokenException exception) when (exception.Failure != ScriptFailure.Throttled)
        {
            html = exception.PageHtml;
        }

        var id = Capture(html);
        return id is null
            ? "failed: the page loaded but could not be stored as a fixture."
            : $"ok: captured fixture {id} from {url}. {DomNote}";
    }

    /// <summary>
    /// Keeps the page a stored script broke on as a fixture and replays the broken script on it, so the author starts from a reproduced failure.
    /// Nothing is thrown: a page that cannot be stored or replayed just leaves the context without a red or green verdict.
    /// </summary>
    public static async Task<FixtureContext> PrepareRepairAsync(
        FixtureStore store,
        string scriptFile,
        Uri url,
        string? brokenHtml,
        string brokenScript,
        bool replay,
        IScriptRunner runner,
        JsonElement schema,
        ScriptInputs? inputs,
        CancellationToken cancellationToken)
    {
        var context = new FixtureContext(store, scriptFile);
        if (string.IsNullOrEmpty(brokenHtml))
        {
            return context;
        }

        Fixture fixture;
        string? html;
        try
        {
            fixture = store.Capture(scriptFile, url, brokenHtml);
            html = store.ReadHtml(scriptFile, fixture.ContentHash);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return context;
        }

        context = context with { BrokenFixture = fixture.ContentHash };
        if (!replay || html is null)
        {
            return context;
        }

        try
        {
            await runner.RunOnFixtureAsync(brokenScript, new FixtureReplay(url, html), schema, inputs, timeout: null, cancellationToken).ConfigureAwait(false);
            return context with { Red = false };
        }
        catch (ScriptBrokenException exception) when (exception.Failure != ScriptFailure.FixtureNetworkBlocked)
        {
            return context with { Red = true, RedFailure = $"{exception.Failure}: {FirstLine(exception.Message)}" };
        }
        catch (Exception exception) when (exception is NotSupportedException or ArgumentException or ScriptBrokenException or InvalidOperationException)
        {
            return context;
        }
    }

    private static string FirstLine(string message)
    {
        var end = message.IndexOfAny(['\r', '\n']);
        return end < 0 ? message : message[..end];
    }

    public string CapturedNote(string? id) => id is null ? "" : $" Fixture {id} holds this page; run drafts on it with run_script_on_fixture. {DomNote}";

    private List<Fixture>? Choose(string? selector, out string? rejection)
    {
        var fixtures = Store.List(context.ScriptFile);
        rejection = null;
        if (string.IsNullOrWhiteSpace(selector))
        {
            if (fixtures.Count == 0)
            {
                rejection = "rejected: no fixtures yet; run_script loads the live page once and keeps it, or call capture_fixture.";
                return null;
            }

            return [.. fixtures];
        }

        var matches = fixtures.Where(fixture => fixture.ContentHash.StartsWith(selector.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count != 1)
        {
            rejection = $"rejected: {(matches.Count == 0 ? "no fixture" : "several fixtures")} '{selector}'. {Listing()}";
            return null;
        }

        return matches;
    }

    private string Listing() =>
        Store.List(context.ScriptFile) is { Count: > 0 } fixtures ? "Fixtures: " + string.Join(", ", fixtures.Select(fixture => fixture.ContentHash)) + "." : "There are no fixtures yet.";

    private async Task<(string Kind, string Line)> RunOneAsync(string script, Fixture fixture, bool withBaseline, CancellationToken cancellationToken)
    {
        var id = fixture.ContentHash;
        var html = Store.ReadHtml(context.ScriptFile, id);
        if (html is null || !fixture.Url.IsAbsoluteUri || fixture.Url.Scheme is not ("http" or "https"))
        {
            return ("failed", $"fixture {id}: cannot be read or replayed");
        }

        var tag = id == context.BrokenFixture ? " (the page the previous script broke on)" : "";
        try
        {
            var run = await runner.RunOnFixtureAsync(script, new FixtureReplay(fixture.Url, html), schema, inputs, timeout: null, cancellationToken).ConfigureAwait(false);
            _green[(script, id)] = run.Data.GetRawText();
            var text = $"fixture {id}{tag}: returned {run.Data.GetRawText()}";
            if (id == context.BrokenFixture)
            {
                text += " - green: the break is fixed on this page";
            }

            return ("ok", withBaseline ? text + "\n" + BaselineComparison(fixture, run.Data) : text);
        }
        catch (ScriptBrokenException exception) when (exception.Failure == ScriptFailure.FixtureNetworkBlocked)
        {
            return ("blocked", $"fixture {id}{tag}: {exception.Message}");
        }
        catch (ScriptBrokenException exception)
        {
            return ("failed", $"fixture {id}{tag}: ({exception.Failure}) {exception.Message}{(id == context.BrokenFixture ? " - still red" : "")}");
        }
        catch (Exception exception) when (exception is NotSupportedException or ArgumentException)
        {
            return exception is NotSupportedException ? ("unsupported", exception.Message) : ("failed", $"fixture {id}{tag}: {exception.Message}");
        }
    }

    private static string BaselineComparison(Fixture fixture, JsonElement draft)
    {
        if (fixture.Baseline is null)
        {
            return "no baseline: no accepted script has returned data on this page yet.";
        }

        JsonElement baseline;
        try
        {
            using var document = JsonDocument.Parse(fixture.Baseline);
            baseline = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return "the stored baseline is not readable.";
        }

        var differences = FixtureDiff.Compare(baseline, draft);
        return differences.Count == 0
            ? "same as the baseline."
            : $"{differences.Count} differences from the baseline:\n" + string.Join('\n', differences.Take(50).Select(difference => "- " + difference));
    }
}
