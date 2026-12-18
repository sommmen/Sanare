using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;

namespace Sanare.Core.Scripting;

/// <summary>How a <see cref="ScriptedExtractor"/> obtained its data.</summary>
public enum ExtractionSource
{
    /// <summary>A stored script ran; no model was called.</summary>
    StoredScript,

    /// <summary>No script existed, so the agent wrote one.</summary>
    Authored,

    /// <summary>The stored script broke or decayed, so the agent wrote a replacement.</summary>
    Repaired,
}

/// <summary>Data extracted from a page, with how it was obtained.</summary>
/// <param name="Data">The extracted data.</param>
/// <param name="Source">How the data was obtained.</param>
/// <param name="Script">The script that produced it.</param>
/// <param name="Breakage">Why the previous script broke, when it was repaired; <see cref="ScriptFailure.Decayed"/> when it only filled fields less often than it used to.</param>
/// <param name="Usage">What the agent run that authored or repaired the script cost, when the harness reports it; <see langword="null"/> when no model was called.</param>
public sealed record ScriptedExtraction<T>(T Data, ExtractionSource Source, StoredScript Script, ScriptBrokenException? Breakage = null, UsageDetails? Usage = null)
{
    /// <summary>Gets which fields of <see cref="Data"/> are filled and which values break their schema keywords, observed once per leaf path; see <see cref="ExtractionQuality"/>.</summary>
    /// <remarks>Set on every result <see cref="ScriptedExtractor"/> returns, whatever its <see cref="Source"/>; <see cref="ExtractionQuality.Empty"/> when built elsewhere.</remarks>
    public ExtractionQuality Quality { get; init; } = ExtractionQuality.Empty;

    /// <summary>Gets the script's health after this extraction: whether its fields are still filled and valid as often as they used to be; see <see cref="ScriptHealthStore"/>.</summary>
    /// <remarks>Set on every result <see cref="ScriptedExtractor"/> returns; <see cref="ScriptHealth.Healthy"/> when built elsewhere or when the health history could not be written.</remarks>
    public ScriptHealth Health { get; init; } = ScriptHealth.Healthy;

    /// <summary>Gets the browser backend that finally served the page: the one the script ran on, or the one the authored script was accepted on. After an escalation (see <see cref="EscalatingScriptRunner"/>) it is not the first backend tried.</summary>
    /// <remarks><see langword="null"/> when built elsewhere.</remarks>
    public BrowserBackend? Backend { get; init; }

    /// <summary>Gets the id of the agent run that authored or repaired the script, which names its transcript and is in the script's commit as <c>Sanare-Session</c>; see <see cref="SessionLog"/>.</summary>
    /// <remarks><see langword="null"/> when a stored script ran or when built elsewhere.</remarks>
    public string? SessionId { get; init; }

    /// <summary>Gets the inputs this extraction ran with; <see langword="null"/> when none were passed.</summary>
    public ScriptInputs? Inputs { get; init; }

    internal string? PageHtml { get; init; }
}

/// <summary>
/// Extracts a schema from a page by running a stored Playwright script, so repeated extraction costs no model tokens.
/// Scripts are stored per page template (see <see cref="ScriptStore"/>), so every page sharing a template runs the first
/// page's script and only a page where it breaks costs a model call. The agent is only called when no script exists yet, or when the stored script breaks or decays and <see cref="RepairBrokenScripts"/>
/// is on and the rewrite budget of <see cref="RepairPolicy"/> is not spent. The agent is given the broken script and the failure, so it patches rather than starts over. A script that no longer compiles or yields no, invalid or
/// incomplete data (a field the schema requires is empty) is rewritten at once; one that throws
/// or times out is run once more first, because that can be a passing hiccup, and rewritten only if it fails again.
/// A script that keeps returning data but fills a field far less often than it used to (see <see cref="ScriptHealth"/>) is
/// rewritten on the next extraction once <see cref="ScriptRepairPolicy"/> allows it, and the rewrite must fill the decayed fields again.
/// </summary>
public sealed class ScriptedExtractor(ExtractionScriptAuthor author, IScriptRunner runner, ScriptStore store, ScriptHealthStore? healthStore = null)
{
    private readonly ScriptHealthStore _health = healthStore ?? new ScriptHealthStore(store.DefaultHealthDirectory);
    private const int MaxRejectionReasonLength = 1000;

    private readonly SessionLog _sessions = new(store.DefaultSessionDirectory);
    private readonly Lazy<FixtureStore> _fixtures = new(() => new FixtureStore(store.DefaultFixtureDirectory));
    private readonly ConcurrentDictionary<string, DateTimeOffset> _failedDecayRepairs = [];
    private readonly ConcurrentDictionary<string, byte> _decayRepairsInFlight = [];

    /// <summary>
    /// Gets the pool whose browsers the script runner uses, when it was made with <see cref="BrowserPool.CreateRunner"/>. Batches and crawls hold it, so its browser stays open from page to page, and a scheduler
    /// reuses it from pass to pass while the interval is shorter than <see cref="BrowserPool.IdleTimeout"/>. The extractor does not own the pool.
    /// </summary>
    public BrowserPool? Pool { get; init; }

    /// <summary>
    /// Gets where the pages scripts ran on are kept, so a repair can replay them offline; <see langword="null"/> for the folder next to the script store, see <see cref="ScriptStore.DefaultFixtureDirectory"/>.
    /// A successful run keeps its page with the script's output as baseline, and a break keeps the broken page.
    /// </summary>
    public FixtureStore? Fixtures { get; init; }

    /// <summary>Gets or sets whether a broken or decayed script is replaced by a newly authored one. When off, a breakage is thrown and a decay is only reported in <see cref="ScriptedExtraction{T}.Health"/>.</summary>
    public bool RepairBrokenScripts { get; set; } = true;

    /// <summary>Gets or sets when a script is rewritten and how often; see <see cref="ScriptRepairPolicy"/>.</summary>
    public ScriptRepairPolicy RepairPolicy
    {
        get;
        set => field = value ?? throw new ArgumentNullException(nameof(value));
    } = new();

    /// <summary>Extracts <typeparamref name="T"/> from <paramref name="url"/>; the schema is generated from the type.</summary>
    /// <exception cref="ScriptBrokenException">The stored script broke and <see cref="RepairBrokenScripts"/> is off.</exception>
    /// <exception cref="ScriptAuthoringException">The agent could not write a working script.</exception>
    public Task<ScriptedExtraction<T>> ExtractAsync<T>(Uri url, CancellationToken cancellationToken = default) =>
        ExtractAsync<T>(url, template: null, cancellationToken);

    /// <summary>Extracts <typeparamref name="T"/> from <paramref name="url"/>, sharing one script across the pages of a template.</summary>
    /// <param name="url">The page to extract from.</param>
    /// <param name="template">The page template whose script to reuse: a URL pattern such as <c>shop.example/products/**</c> or a key of your choosing, or <see langword="null"/> for one script per exact URL.</param>
    /// <param name="cancellationToken">Cancels extraction; required so a call passing only a token keeps binding to the overload without a template.</param>
    /// <exception cref="ScriptBrokenException">The stored script broke and <see cref="RepairBrokenScripts"/> is off.</exception>
    /// <exception cref="ScriptAuthoringException">The agent could not write a working script.</exception>
    public async Task<ScriptedExtraction<T>> ExtractAsync<T>(Uri url, string? template, CancellationToken cancellationToken)
    {
        var result = await ExtractAsync(url, SchemaJson.Create<T>(), template, cancellationToken).ConfigureAwait(false);
        var data = result.Data.Deserialize<T>(SchemaJson.Options)
            ?? throw new JsonException($"The extracted data could not be read as {typeof(T).Name}.");
        return new ScriptedExtraction<T>(data, result.Source, result.Script, result.Breakage, result.Usage) { Quality = result.Quality, Health = result.Health, Backend = result.Backend, SessionId = result.SessionId, Inputs = result.Inputs };
    }

    /// <summary>Extracts <typeparamref name="T"/> from <paramref name="url"/> with script inputs; one stored script serves every value of the same input shape.</summary>
    /// <param name="url">The page to extract from.</param>
    /// <param name="inputs">The values and files the script reads; see <see cref="ScriptInputs"/>.</param>
    /// <param name="template">The page template whose script to reuse, or <see langword="null"/> for one script per exact URL.</param>
    /// <param name="cancellationToken">Cancels extraction.</param>
    /// <exception cref="ScriptInputException"><paramref name="inputs"/> are invalid, for example a file over <see cref="ScriptInputs.MaxFileBytes"/>; thrown before any browser or model work.</exception>
    /// <exception cref="ScriptBrokenException">The stored script broke and <see cref="RepairBrokenScripts"/> is off.</exception>
    /// <exception cref="ScriptAuthoringException">The agent could not write a working script.</exception>
    public async Task<ScriptedExtraction<T>> ExtractAsync<T>(Uri url, ScriptInputs inputs, string? template, CancellationToken cancellationToken)
    {
        var result = await ExtractAsync(url, SchemaJson.Create<T>(), inputs, template, cancellationToken).ConfigureAwait(false);
        var data = result.Data.Deserialize<T>(SchemaJson.Options)
            ?? throw new JsonException($"The extracted data could not be read as {typeof(T).Name}.");
        return new ScriptedExtraction<T>(data, result.Source, result.Script, result.Breakage, result.Usage) { Quality = result.Quality, Health = result.Health, Backend = result.Backend, SessionId = result.SessionId, Inputs = result.Inputs };
    }

    /// <summary>Extracts data matching an arbitrary JSON <paramref name="schema"/> from <paramref name="url"/>.</summary>
    /// <exception cref="ScriptBrokenException">The stored script broke and <see cref="RepairBrokenScripts"/> is off.</exception>
    /// <exception cref="ScriptAuthoringException">The agent could not write a working script.</exception>
    public Task<ScriptedExtraction<JsonElement>> ExtractAsync(Uri url, JsonElement schema, CancellationToken cancellationToken = default) =>
        ExtractAsync(url, schema, template: null, cancellationToken);

    /// <summary>Extracts data matching an arbitrary JSON <paramref name="schema"/> from <paramref name="url"/>, sharing one script across the pages of a template.</summary>
    /// <param name="url">The page to extract from.</param>
    /// <param name="schema">The JSON Schema of the data to extract.</param>
    /// <param name="template">The page template whose script to reuse: a URL pattern such as <c>shop.example/products/**</c> or a key of your choosing, or <see langword="null"/> for one script per exact URL.</param>
    /// <param name="cancellationToken">Cancels extraction; required so a call passing only a token keeps binding to the overload without a template.</param>
    /// <exception cref="ScriptBrokenException">The stored script broke and <see cref="RepairBrokenScripts"/> is off.</exception>
    /// <exception cref="ScriptAuthoringException">The agent could not write a working script.</exception>
    public Task<ScriptedExtraction<JsonElement>> ExtractAsync(
        Uri url,
        JsonElement schema,
        string? template,
        CancellationToken cancellationToken) =>
        ExtractCoreAsync(url, schema, null, template, cancellationToken);

    /// <summary>Extracts data matching <paramref name="schema"/> from <paramref name="url"/> with script inputs; one stored script serves every value of the same input shape.</summary>
    /// <param name="url">The page to extract from.</param>
    /// <param name="schema">The JSON Schema of the data to extract.</param>
    /// <param name="inputs">The values and files the script reads; see <see cref="ScriptInputs"/>.</param>
    /// <param name="template">The page template whose script to reuse, or <see langword="null"/> for one script per exact URL.</param>
    /// <param name="cancellationToken">Cancels extraction.</param>
    /// <exception cref="ScriptInputException"><paramref name="inputs"/> are invalid, for example a file over <see cref="ScriptInputs.MaxFileBytes"/>; thrown before any browser or model work.</exception>
    /// <exception cref="ScriptBrokenException">The stored script broke and <see cref="RepairBrokenScripts"/> is off.</exception>
    /// <exception cref="ScriptAuthoringException">The agent could not write a working script.</exception>
    public Task<ScriptedExtraction<JsonElement>> ExtractAsync(
        Uri url,
        JsonElement schema,
        ScriptInputs inputs,
        string? template,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        return ExtractCoreAsync(url, schema, inputs, template, cancellationToken);
    }

    private async Task<ScriptedExtraction<JsonElement>> ExtractCoreAsync(
        Uri url,
        JsonElement schema,
        ScriptInputs? inputs,
        string? template,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(url);
        inputs?.Validate();
        if (inputs is { IsEmpty: true })
        {
            inputs = null;
        }

        var stored = store.Find(url, schema, template, inputs);
        if (stored is null)
        {
            return await AuthorAsync(url, schema, inputs, template, ExtractionSource.Authored, breakage: null, brokenScript: null, decayedPaths: null, cancellationToken).ConfigureAwait(false);
        }

        var (run, breakage) = await TryRunStoredAsync(stored, url, schema, inputs, template, cancellationToken).ConfigureAwait(false);

        // A blocked page says nothing about the script; rewriting it would cost a model call and replace a working script.
        if (breakage is { Failure: ScriptFailure.Throttled })
        {
            throw breakage;
        }

        // A throw or timeout can be a passing network or site hiccup, so the script gets one more run before it is
        // rewritten. Removed elements also surface this way, which is why a second failure does count as a change.
        if (run is null && !PageProbablyChanged(breakage!))
        {
            (run, breakage) = await TryRunStoredAsync(stored, url, schema, inputs, template, cancellationToken).ConfigureAwait(false);
            if (breakage is { Failure: ScriptFailure.Throttled })
            {
                throw breakage;
            }
        }

        if (run is not null)
        {
            return await RepairDecayAsync(stored, run, url, schema, inputs, template, cancellationToken).ConfigureAwait(false);
        }

        if (BrowserUnavailable(breakage!) || RewriteBudgetSpent(url, schema, inputs, template))
        {
            throw breakage!;
        }

        return await AuthorAsync(url, schema, inputs, template, ExtractionSource.Repaired, breakage, stored.Script, decayedPaths: null, cancellationToken).ConfigureAwait(false);
    }

    // With repair off a breakage propagates from the first run.
    private async Task<(ScriptedExtraction<JsonElement>? Run, ScriptBrokenException? Breakage)> TryRunStoredAsync(
        StoredScript stored,
        Uri url,
        JsonElement schema,
        ScriptInputs? inputs,
        string? template,
        CancellationToken cancellationToken)
    {
        try
        {
            return (await RunStoredAsync(stored, url, schema, inputs, template, cancellationToken).ConfigureAwait(false), null);
        }
        catch (ScriptBrokenException exception) when (RepairBrokenScripts)
        {
            return (null, exception);
        }
    }

    // The stored script returned data, so a rewrite that fails is not an error: the extraction keeps its data and the
    // decay stays visible in its health.
    private async Task<ScriptedExtraction<JsonElement>> RepairDecayAsync(
        StoredScript stored,
        ScriptedExtraction<JsonElement> run,
        Uri url,
        JsonElement schema,
        ScriptInputs? inputs,
        string? template,
        CancellationToken cancellationToken)
    {
        var key = Path.GetFileName(stored.Path);
        if (!ShouldRepairDecay(stored, run.Health, url, schema, inputs, template) || !_decayRepairsInFlight.TryAdd(key, 0))
        {
            return run;
        }

        try
        {
            var decayed = run.Health.Paths.Where(path => path.Status == ScriptHealthStatus.Decayed).ToList();
            var rejected = run.Health.RejectedReason;
            var decayedPaths = rejected is null ? decayed.Select(path => new DecayedPath(path.Path, path.ReferenceUrls.LastOrDefault())).ToList() : null;
            var breakage = rejected is null
                ? new ScriptBrokenException(ScriptFailure.Decayed, string.Join("; ", decayed.SelectMany(path => path.Reasons))) { PageHtml = run.PageHtml }
                : new ScriptBrokenException(ScriptFailure.Rejected, ScriptHealth.RejectionPrefix + rejected) { PageHtml = run.PageHtml };
            var repaired = await AuthorAsync(url, schema, inputs, template, ExtractionSource.Repaired, breakage, stored.Script, decayedPaths, cancellationToken).ConfigureAwait(false);
            _failedDecayRepairs.TryRemove(key, out _);
            return repaired;
        }
        catch (Exception exception) when (exception is ScriptAuthoringException or ScriptBrokenException or IOException or UnauthorizedAccessException or LibGit2Sharp.LibGit2SharpException)
        {
            // A failed attempt spends no rewrite, so without this pause every page of the template would call the agent again.
            _failedDecayRepairs[key] = _health.Clock.GetUtcNow();
            return run;
        }
        finally
        {
            _decayRepairsInFlight.TryRemove(key, out _);
        }
    }

    private bool ShouldRepairDecay(StoredScript stored, ScriptHealth health, Uri url, JsonElement schema, ScriptInputs? inputs, string? template)
    {
        var policy = RepairPolicy;
        var now = _health.Clock.GetUtcNow();
        return RepairBrokenScripts
            && policy.RepairOnDecay
            && health is { Status: ScriptHealthStatus.Decayed, DecayedSince: { } since }
            && now - since >= policy.RepairDelay
            && !(_failedDecayRepairs.TryGetValue(Path.GetFileName(stored.Path), out var failedAt) && now - failedAt < policy.RewriteWindow)
            && PolicyAllowsRepair(policy, health)
            && !RewriteBudgetSpent(url, schema, inputs, template);
    }

    // A throwing veto must not fail an extraction that already has its data, so it counts as "do not repair".
    private static bool PolicyAllowsRepair(ScriptRepairPolicy policy, ScriptHealth health)
    {
        try
        {
            return policy.ShouldRepair?.Invoke(health) ?? true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Returns the health of the script that extracts <typeparamref name="T"/> from <paramref name="url"/>, as last recorded, without extracting.</summary>
    /// <param name="url">A page of the template, or the page itself without one.</param>
    /// <param name="template">The page template the script is stored under.</param>
    /// <returns>The recorded health, or <see cref="ScriptHealth.Healthy"/> when none was recorded yet.</returns>
    /// <exception cref="ArgumentException"><paramref name="template"/> is a URL pattern that does not match <paramref name="url"/>.</exception>
    public ScriptHealth GetHealth<T>(Uri url, string? template = null) => GetHealth(url, SchemaJson.Create<T>(), template);

    /// <summary>Returns the health of the script that extracts <paramref name="schema"/> from <paramref name="url"/>, as last recorded, without extracting.</summary>
    /// <param name="url">A page of the template, or the page itself without one.</param>
    /// <param name="schema">The JSON Schema the script returns.</param>
    /// <param name="template">The page template the script is stored under.</param>
    /// <returns>The recorded health, or <see cref="ScriptHealth.Healthy"/> when none was recorded yet.</returns>
    /// <exception cref="ArgumentException"><paramref name="template"/> is a URL pattern that does not match <paramref name="url"/>.</exception>
    public ScriptHealth GetHealth(Uri url, JsonElement schema, string? template = null) => HealthOf(url, schema, null, template);

    /// <summary>Returns the health of the script that extracts <paramref name="schema"/> from <paramref name="url"/> with inputs of the shape of <paramref name="inputs"/>, as last recorded, without extracting.</summary>
    /// <param name="url">A page of the template, or the page itself without one.</param>
    /// <param name="schema">The JSON Schema the script returns.</param>
    /// <param name="inputs">Inputs of the script's shape; their values and files do not matter.</param>
    /// <param name="template">The page template the script is stored under.</param>
    /// <returns>The recorded health, or <see cref="ScriptHealth.Healthy"/> when none was recorded yet.</returns>
    /// <exception cref="ArgumentException"><paramref name="template"/> is a URL pattern that does not match <paramref name="url"/>.</exception>
    public ScriptHealth GetHealth(Uri url, JsonElement schema, ScriptInputs inputs, string? template) => HealthOf(url, schema, inputs, template);

    /// <summary>Reports that the consumer rejected the data it got for <typeparamref name="T"/> from <paramref name="url"/>; see <see cref="ReportRejected(Uri, JsonElement, string?, string)"/>.</summary>
    /// <param name="url">The page the rejected data was extracted from.</param>
    /// <param name="template">The page template the script is stored under.</param>
    /// <param name="reason">Why the data was rejected; it is shown to the agent that rewrites the script.</param>
    /// <returns><see langword="true"/> when a stored script was marked; <see langword="false"/> when none exists for that key.</returns>
    public bool ReportRejected<T>(Uri url, string? template, string reason) => ReportRejected(url, SchemaJson.Create<T>(), template, reason);

    /// <summary>Reports that the consumer rejected the data it got from <paramref name="url"/>, so the stored script no longer counts as working.</summary>
    /// <param name="url">The page the rejected data was extracted from.</param>
    /// <param name="schema">The JSON Schema the script returns.</param>
    /// <param name="template">The page template the script is stored under.</param>
    /// <param name="reason">Why the data was rejected, for example <c>rate 39 is out of bounds</c>; it is shown to the agent that rewrites the script and kept to 1000 characters.</param>
    /// <returns><see langword="true"/> when a stored script was marked; <see langword="false"/> when none exists for that key, which changes nothing.</returns>
    /// <remarks>
    /// The script's health becomes <see cref="ScriptHealthStatus.Decayed"/> with the reason <c>rejected by consumer: &lt;reason&gt;</c>, the page is removed from the pages the script is verified on, and
    /// the next extraction through the script rewrites it as a decayed script is, under <see cref="RepairPolicy"/>. Reporting again before then only replaces the reason.
    /// See <c>docs/extraction-health.md</c>.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="reason"/> is blank, or <paramref name="template"/> is a URL pattern that does not match <paramref name="url"/>.</exception>
    public bool ReportRejected(Uri url, JsonElement schema, string? template, string reason) => ReportRejectedCore(url, schema, null, template, reason);

    /// <summary>Reports that the consumer rejected the data it got from <paramref name="url"/> with <paramref name="inputs"/> of the shape of the script's; see <see cref="ReportRejected(Uri, JsonElement, string?, string)"/>.</summary>
    /// <param name="url">The page the rejected data was extracted from.</param>
    /// <param name="schema">The JSON Schema the script returns.</param>
    /// <param name="inputs">Inputs of the script's shape; their values and files do not matter.</param>
    /// <param name="template">The page template the script is stored under.</param>
    /// <param name="reason">Why the data was rejected.</param>
    /// <returns><see langword="true"/> when a stored script was marked; <see langword="false"/> when none exists for that key.</returns>
    public bool ReportRejected(Uri url, JsonElement schema, ScriptInputs inputs, string? template, string reason)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        return ReportRejectedCore(url, schema, inputs.IsEmpty ? null : inputs, template, reason);
    }

    private bool ReportRejectedCore(Uri url, JsonElement schema, ScriptInputs? inputs, string? template, string reason)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var stored = store.Find(url, schema, template, inputs);
        if (stored is null)
        {
            return false;
        }

        _health.Reject(Path.GetFileName(stored.Path), Truncate(reason.Trim()));
        try
        {
            store.Unverify(url, schema, inputs, template);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or LibGit2Sharp.LibGit2SharpException)
        {
            // Best effort: the verdict is recorded in the health, which is what triggers the repair.
        }

        return true;
    }

    private static string Truncate(string reason)
    {
        if (reason.Length <= MaxRejectionReasonLength)
        {
            return reason;
        }

        var length = char.IsHighSurrogate(reason[MaxRejectionReasonLength - 1]) ? MaxRejectionReasonLength - 1 : MaxRejectionReasonLength;
        return reason[..length];
    }

    private ScriptHealth HealthOf(Uri url, JsonElement schema, ScriptInputs? inputs, string? template)
    {
        ArgumentNullException.ThrowIfNull(url);
        return _health.Get(ScriptStore.FileName(url, schema, ScriptTemplate.KeyFor(url, template), ScriptInputSignature.For(inputs)));
    }

    /// <summary>Extracts the same schema from each of <paramref name="urls"/> in turn, so one failing page does not stop the run.</summary>
    /// <param name="urls">The pages to extract from.</param>
    /// <param name="schema">The JSON Schema of the data to extract.</param>
    /// <param name="template">The page template whose script the pages share; the first page authors it and the rest reuse it. See <see cref="ExtractAsync(Uri, JsonElement, string?, CancellationToken)"/>.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>One result per page, in order. A page whose script broke or could not be written is reported in its result, not thrown.</returns>
    public Task<IReadOnlyList<BatchExtractionResult>> ExtractBatchAsync(
        IEnumerable<Uri> urls,
        JsonElement schema,
        string? template = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(urls);
        return ExtractionCrawler.ExtractBatchAsync(urls, (url, token) => ExtractAsync(url, schema, template, token), cancellationToken, Hold);
    }

    /// <summary>Extracts a paginated listing by following its "next page" link from one page to the next.</summary>
    /// <param name="url">The first page.</param>
    /// <param name="schema">The JSON Schema of each page's data, including the field that holds the next page's link.</param>
    /// <param name="nextPage">Reads the next page's link, absolute or relative to the current page, from a page's data; returns <see langword="null"/> on the last page.</param>
    /// <param name="template">The page template whose script every page shares; without one each page gets its own script.</param>
    /// <param name="maxPages">The most pages to extract.</param>
    /// <param name="cancellationToken">Cancels the crawl.</param>
    /// <remarks>
    /// The link field is empty on the last page, so leave it out of the schema's <c>required</c>.
    /// The crawl also stops when a link is not http(s), leaves the first page's host or points at a page it already extracted.
    /// A page that cannot be extracted throws as <see cref="ExtractAsync(Uri, JsonElement, string?, CancellationToken)"/> does.
    /// </remarks>
    public IAsyncEnumerable<ScriptedExtraction<JsonElement>> ExtractPagesAsync(
        Uri url,
        JsonElement schema,
        Func<JsonElement, Uri?> nextPage,
        string? template = null,
        int maxPages = 10,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(nextPage);
        return ExtractionCrawler.ExtractPagesAsync(url, (page, token) => ExtractAsync(page, schema, template, token), nextPage, maxPages, cancellationToken, Hold);
    }

    private IAsyncDisposable? Hold() => Pool?.Hold();

    private FixtureStore FixtureStore => Fixtures ?? _fixtures.Value;

    private bool RewriteBudgetSpent(Uri url, JsonElement schema, ScriptInputs? inputs, string? template) =>
        RepairPolicy.MaxRewrites is { } limit
        && store.CountRewrites(url, schema, inputs, RepairPolicy.RewriteWindow, template) >= limit;

    private async Task<ScriptedExtraction<JsonElement>> RunStoredAsync(
        StoredScript stored,
        Uri url,
        JsonElement schema,
        ScriptInputs? inputs,
        string? template,
        CancellationToken cancellationToken)
    {
        var run = await runner.RunScriptAsync(stored.Script, url, schema, inputs, timeout: null, cancellationToken).ConfigureAwait(false);
        if (!IsRejected(stored))
        {
            RecordVerification(url, schema, inputs, template);
        }

        var quality = JsonSchemaChecker.Observe(run.Data, schema, _health.Rules);
        var health = RecordHealth(stored, quality, url);
        KeepPage(stored, url, run.PageHtml, health.Status == ScriptHealthStatus.Decayed || IsRejected(stored) ? null : run.Data.GetRawText());
        return new ScriptedExtraction<JsonElement>(run.Data, ExtractionSource.StoredScript, stored) { Quality = quality, Health = health, Backend = run.Backend, Inputs = inputs, PageHtml = run.PageHtml };
    }

    // The run already has its data; failing to keep its page must not fail the extraction.
    private void KeepPage(StoredScript script, Uri url, string? html, string? baseline)
    {
        if (string.IsNullOrEmpty(html))
        {
            return;
        }

        try
        {
            FixtureStore.Capture(Path.GetFileName(script.Path), url, html, baseline);
        }
        catch (Exception exception) when (        exception is IOException or UnauthorizedAccessException or ArgumentException or UriFormatException)
        {
            // Best effort: the next run keeps its page.
        }
    }

    // A rejected script must not be counted as verified on the page again until it is rewritten.
    private bool IsRejected(StoredScript script)
    {
        try
        {
            return _health.Get(Path.GetFileName(script.Path)).RejectedReason is not null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // The data is already extracted; a health history that cannot be read or written must not fail the extraction.
    private ScriptHealth RecordHealth(StoredScript script, ExtractionQuality quality, Uri url)
    {
        try
        {
            return _health.Record(Path.GetFileName(script.Path), quality, url);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return ScriptHealth.Healthy;
        }
    }

    // The recent values describe the script that was just replaced; kept, they would have the new one repaired again at once.
    private void ResetRecentHealth(StoredScript script)
    {
        try
        {
            _health.ResetRecent(Path.GetFileName(script.Path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best effort: the window rolls over as the new script's pages are recorded.
        }
    }

    // The data is already extracted; failing to note which pages the script works on must not fail the extraction.
    private void RecordVerification(Uri url, JsonElement schema, ScriptInputs? inputs, string? template)
    {
        try
        {
            store.RecordVerification(url, schema, inputs, template);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or LibGit2Sharp.LibGit2SharpException)
        {
            // Best effort: the next successful run records the page again.
        }
    }

    // The runner words failures to open a browser page "The browser ..." and script failures "The script ..."; a dead
    // browser says nothing about the script, so it must not cost a rewrite.
    private static bool BrowserUnavailable(ScriptBrokenException breakage) =>
        breakage.Failure is ScriptFailure.Runtime or ScriptFailure.Timeout
        && breakage.Message.StartsWith("The browser ", StringComparison.Ordinal);

    private static bool PageProbablyChanged(ScriptBrokenException breakage) =>
        breakage.Failure is ScriptFailure.Compilation or ScriptFailure.NoData or ScriptFailure.InvalidOutput
            or ScriptFailure.RequiredFieldEmpty;



    private async Task<ScriptedExtraction<JsonElement>> AuthorAsync(
        Uri url,
        JsonElement schema,
        ScriptInputs? inputs,
        string? template,
        ExtractionSource source,
        ScriptBrokenException? breakage,
        string? brokenScript,
        IReadOnlyList<DecayedPath>? decayedPaths,
        CancellationToken cancellationToken)
    {
        var decayed = breakage?.Failure is ScriptFailure.Decayed or ScriptFailure.Rejected;
        var failure = breakage is null ? null : decayed ? breakage.Message : $"{breakage.Failure}: {breakage.Message}";
        var scriptFile = ScriptStore.FileName(url, schema, ScriptTemplate.KeyFor(url, template), ScriptInputSignature.For(inputs));
        var fixtures = breakage is not null && brokenScript is not null
            ? await AuthorFixtures.PrepareRepairAsync(FixtureStore, scriptFile, url, breakage.PageHtml, brokenScript, replay: !decayed, runner, schema, inputs, cancellationToken).ConfigureAwait(false)
            : new FixtureContext(FixtureStore, scriptFile);
        var authored = await author.AuthorAsync(url, schema, failure, brokenScript, decayedPaths, cancellationToken, fallbackSessions: _sessions, inputs: inputs, fixtures: fixtures).ConfigureAwait(false);
        var saved = store.Save(
            url,
            schema,
            authored.Script,
            failure is null ? null : $"The previous script {(breakage?.Failure == ScriptFailure.Rejected ? "was rejected" : decayed ? "decayed" : "broke")} on {url}: {failure}",
            template,
            authored.SessionId,
            inputs);
        var quality = JsonSchemaChecker.Observe(authored.SampleData, schema, _health.Rules);
        if (source == ExtractionSource.Repaired)
        {
            ResetRecentHealth(saved);
        }

        return new ScriptedExtraction<JsonElement>(authored.SampleData, source, saved, breakage, authored.Usage)
        {
            Quality = quality,
            Health = RecordHealth(saved, quality, url),
            Backend = authored.Backend,
            SessionId = authored.SessionId,
            Inputs = inputs,
        };
    }
}
