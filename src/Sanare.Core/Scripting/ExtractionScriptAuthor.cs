using System.Text.Json;
using GitHub.Copilot;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Sanare.Core.Agents;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Throttling;
using Sanare.ScriptHost;

namespace Sanare.Core.Scripting;

/// <summary>
/// Has a Copilot-harness agent write a C# Playwright script that extracts a schema from a page. The agent inspects the
/// page with agent-browser, tries drafts with <c>run_script</c> (which runs them for real and checks the output against
/// the schema) and hands over the final script with <c>submit_script</c>, which only accepts a script that passes.
/// </summary>
public sealed class ExtractionScriptAuthor
{
    private readonly IAgentFactory _agents;
    private readonly IBrowserSession? _browser;
    private readonly IScriptRunner? _runner;
    private readonly BrowserPool? _pool;
    private readonly IChallengeDetector? _challengeDetector;

    /// <summary>Initializes a new instance of the <see cref="ExtractionScriptAuthor"/> class that inspects and runs drafts on one fixed browser.</summary>
    /// <param name="agents">Creates the agent.</param>
    /// <param name="browser">The browser the agent inspects pages with.</param>
    /// <param name="runner">Runs the agent's drafts.</param>
    /// <param name="sessions">
    /// Where each run's transcript is written, see <see cref="SessionLog"/>; <see langword="null"/> records nothing when the author is used
    /// on its own, and a <see cref="ScriptedExtractor"/> then records next to its <see cref="ScriptStore"/>. Pass <see cref="SessionLog.None"/> to record nothing there too.
    /// </param>
    public ExtractionScriptAuthor(IAgentFactory agents, IBrowserSession browser, IScriptRunner runner, SessionLog? sessions = null)
    {
        ArgumentNullException.ThrowIfNull(agents);
        ArgumentNullException.ThrowIfNull(browser);
        ArgumentNullException.ThrowIfNull(runner);
        _agents = agents;
        _browser = browser;
        _runner = runner;
        Sessions = sessions;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ExtractionScriptAuthor"/> class that leases a browser from <paramref name="pool"/> for each
    /// <see cref="AuthorAsync(Uri, JsonElement, string?, string?, CancellationToken)"/> call: the agent inspects the page and every draft and check runs
    /// on that one leased browser, which is returned when the call ends. Authoring does not escalate to another backend.
    /// </summary>
    /// <param name="agents">Creates the agent.</param>
    /// <param name="pool">The pool to lease from; the caller owns it and the author never disposes it.</param>
    /// <param name="sessions">Where each run's transcript is written; see the other constructor.</param>
    /// <param name="challengeDetector">Recognises a challenge page served with a 200 while running drafts, or <see langword="null"/> for none.</param>
    public ExtractionScriptAuthor(IAgentFactory agents, BrowserPool pool, SessionLog? sessions = null, IChallengeDetector? challengeDetector = null)
    {
        ArgumentNullException.ThrowIfNull(agents);
        ArgumentNullException.ThrowIfNull(pool);
        _agents = agents;
        _pool = pool;
        _challengeDetector = challengeDetector;
        Sessions = sessions;
    }
    internal const string RunToolName = "run_script";
    internal const string SubmitToolName = "submit_script";

    private static readonly JsonElement ScriptParameters = SchemaJson.Parse("""
        {
          "type": "object",
          "properties": {
            "script": { "type": "string", "description": "The complete C# script body." }
          },
          "required": ["script"]
        }
        """);

    private static readonly JsonElement FixtureScriptParameters = SchemaJson.Parse("""
        {
          "type": "object",
          "properties": {
            "script": { "type": "string", "description": "The complete C# script body." },
            "fixture": { "type": "string", "description": "Optional fixture id (or its first characters) to run on; every fixture when omitted." }
          },
          "required": ["script"]
        }
        """);

    private static readonly JsonElement NoParameters = SchemaJson.Parse("""{ "type": "object", "properties": {} }""");

    private static readonly JsonElement SubmitParameters = SchemaJson.Parse("""
        {
          "type": "object",
          "properties": {
            "script": { "type": "string", "description": "The complete C# script body." },
            "alternate_inputs": { "type": "object", "description": "Only when the page was given inputs: other valid input values you saw on the page that change the result. The script is run again with them and must return different data." }
          },
          "required": ["script"]
        }
        """);

    /// <summary>
    /// Gets the factory that creates the logger of each run's lifecycle: Information for session start, end and token usage, Warning
    /// for a rejected or blocked tool outcome and Debug for each tool call, under the category <c>Sanare.Scripting.ExtractionScriptAuthor</c>.
    /// <see langword="null"/> logs nothing. It is independent of <see cref="Sessions"/>, and no page content, script, input or error text is ever logged.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>
    /// Gets a value indicating whether the agent is instrumented with OpenTelemetry under the activity source name <c>Sanare</c>; the host
    /// adds <c>.AddSource("Sanare")</c> to its tracer provider and owns the exporter. Off by default, and sensitive data is never recorded.
    /// </summary>
    public bool EnableOpenTelemetry { get; init; }

    /// <summary>Gets the maximum number of live executions per authoring call, including reference and input checks.</summary>
    public int MaxLiveRuns
    {
        get;
        init => field = value >= 1 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    } = 3;

    internal Func<IBrowserSession, IScriptRunner>? RunnerFactory { get; init; }

    /// <summary>Gets where each run's transcript is written, or <see langword="null"/> when none was given.</summary>
    public SessionLog? Sessions { get; }

    /// <summary>Writes and verifies a script that extracts <paramref name="schema"/> from <paramref name="url"/>.</summary>
    /// <param name="url">The page the script must extract from.</param>
    /// <param name="schema">
    /// The JSON Schema of the data to extract. Every field not listed in <c>required</c> should be nullable; a required
    /// field must be filled on the page, or the draft is rejected.
    /// </param>
    /// <param name="previousFailure">Why the previous script for this page broke, when repairing one.</param>
    /// <param name="previousScript">The script that broke, when repairing one; the agent patches it instead of starting over.</param>
    /// <param name="cancellationToken">Cancels authoring.</param>
    /// <exception cref="ScriptAuthoringException">The agent finished without submitting a working script; <see cref="ScriptAuthoringException.SessionId"/> names the run's transcript.</exception>
    public Task<AuthoredScript> AuthorAsync(
        Uri url,
        JsonElement schema,
        string? previousFailure = null,
        string? previousScript = null,
        CancellationToken cancellationToken = default) =>
        AuthorAsync(url, schema, previousFailure, previousScript, decayedPaths: null, cancellationToken, qualityRules: null, fallbackSessions: null);

    internal async Task<AuthoredScript> AuthorAsync(
        Uri url,
        JsonElement schema,
        string? previousFailure,
        string? previousScript,
        IReadOnlyList<DecayedPath>? decayedPaths,
        CancellationToken cancellationToken,
        QualityRules? qualityRules = null,
        SessionLog? fallbackSessions = null,
        ScriptInputs? inputs = null,
        FixtureContext? fixtures = null)
    {
        ArgumentNullException.ThrowIfNull(url);
        inputs = ValidatedInputs(inputs);

        var transcript = (Sessions ?? fallbackSessions ?? SessionLog.None).Start(url, schema, _agents.Model, previousFailure, inputs);
        var log = new AuthorLog(LoggerFactory?.CreateLogger(AuthorLog.Category), transcript.Id);
        var startedAt = transcript.Now();
        log.Started(url);
        var outcome = SessionTranscript.OutcomeFailed;
        string? error = null;
        BrowserLease? lease = null;
        try
        {
            lease = _pool is null ? null : await _pool.LeaseAsync(cancellationToken).ConfigureAwait(false);
            var (browser, runner) = BrowserAndRunner(lease);
            var authored = await AuthorCoreAsync(transcript, log, browser, runner, lease, url, schema, inputs, previousFailure, previousScript, decayedPaths, qualityRules, fixtures, cancellationToken).ConfigureAwait(false);
            outcome = SessionTranscript.OutcomeAccepted;
            return authored;
        }
        catch (OperationCanceledException exception)
        {
            outcome = SessionTranscript.OutcomeCancelled;
            error = exception.Message;
            throw;
        }
        catch (Exception exception)
        {
            error = exception.Message;
            throw;
        }
        finally
        {
            await EndSessionAsync(lease, log, transcript, startedAt, outcome, error).ConfigureAwait(false);
        }
    }

    private static ScriptInputs? ValidatedInputs(ScriptInputs? inputs)
    {
        inputs?.Validate();
        return inputs is { IsEmpty: true } ? null : inputs;
    }

    private (IBrowserSession Browser, IScriptRunner Runner) BrowserAndRunner(BrowserLease? lease) =>
        lease is null
            ? (_browser!, _runner!)
            : (lease.Session, RunnerFactory?.Invoke(lease.Session) ?? new PlaywrightScriptRunner(lease.Session, _challengeDetector, _pool!.RateLimiter));

    private static async Task EndSessionAsync(BrowserLease? lease, AuthorLog log, SessionTranscript transcript, long startedAt, string outcome, string? error)
    {
        try
        {
            if (lease is not null)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            try
            {
                log.Ended(outcome, transcript.ElapsedMs(startedAt));
                transcript.End(outcome, error);
            }
            finally
            {
                transcript.Dispose();
            }
        }
    }
    private async Task<AuthoredScript> AuthorCoreAsync(
        SessionTranscript transcript,
        AuthorLog log,
        IBrowserSession browser,
        IScriptRunner runner,
        BrowserLease? lease,
        Uri url,
        JsonElement schema,
        ScriptInputs? inputs,
        string? previousFailure,
        string? previousScript,
        IReadOnlyList<DecayedPath>? decayedPaths,
        QualityRules? qualityRules,
        FixtureContext? fixtureContext,
        CancellationToken cancellationToken)
    {
        var budget = new LiveRunBudget(MaxLiveRuns);
        var fixtures = fixtureContext is null ? null : new AuthorFixtures(fixtureContext, runner, url, schema, inputs);
        AuthoredScript? accepted = null;
        string? lastRejection = null;
        ScriptBrokenException? blocked = null;

        async Task<string> RunDraftAsync(JsonElement arguments, CancellationToken ct)
        {
            if (!TryGetScript(arguments, out var script))
            {
                return "rejected: pass the script as the 'script' argument.";
            }

            if (fixtures is { CanRunOffline: true } && await fixtures.RunAsync(script, GetFixture(arguments), ct).ConfigureAwait(false) is { } offline)
            {
                return offline;
            }

            // Without offline replay the agent can only iterate live, so those drafts stay unmetered.
            if (fixtures is { OfflineUnsupported: false } && !budget.TryCharge())
            {
                return "rejected: live run budget used";
            }

            string? fixtureNote = null;
            try
            {
                var run = await runner.RunScriptAsync(script, url, schema, inputs, timeout: null, ct).ConfigureAwait(false);
                var data = run.Data;
                blocked = null;
                fixtureNote = fixtures?.CapturedNote(fixtures.Capture(run.PageHtml));
                return await CheckDecayedAsync(runner, script, url, schema, inputs, data, decayedPaths, qualityRules, ct).ConfigureAwait(false) is { } stillEmpty
                    ? $"failed: {stillEmpty}{fixtureNote}"
                    : $"ok: the script returned {data.GetRawText()}{fixtureNote}";
            }
            catch (ScriptBrokenException exception) when (exception.Failure == ScriptFailure.Throttled)
            {
                blocked = exception;
                return BlockedMessage(exception);
            }
            catch (ScriptBrokenException exception)
            {
                blocked = null;
                DiscardIfBrowserDied(exception);
                return $"failed ({exception.Failure}): {exception.Message}{fixtures?.CapturedNote(fixtures.Capture(exception.PageHtml))}";
            }
        }

        async Task<string> RunOnFixtureAsync(JsonElement arguments, CancellationToken ct)
        {
            if (!TryGetScript(arguments, out var script))
            {
                return "rejected: pass the script as the 'script' argument.";
            }

            return await fixtures!.RunAsync(script, GetFixture(arguments), ct).ConfigureAwait(false)
                ?? "failed: offline runs are not available with this browser; use run_script or submit_script.";
        }

        async Task<string> DiffAsync(JsonElement arguments, CancellationToken ct) =>
            TryGetScript(arguments, out var script)
                ? await fixtures!.DiffAsync(script, GetFixture(arguments), ct).ConfigureAwait(false)
                : "rejected: pass the script as the 'script' argument.";

        async Task<string> CaptureAsync(JsonElement arguments, CancellationToken ct)
        {
            if (!budget.TryCharge())
            {
                return "rejected: live run budget used";
            }

            try
            {
                return await fixtures!.CaptureLiveAsync(ct).ConfigureAwait(false);
            }
            catch (ScriptBrokenException exception) when (exception.Failure == ScriptFailure.Throttled)
            {
                blocked = exception;
                return BlockedMessage(exception);
            }
            catch (ScriptBrokenException exception)
            {
                DiscardIfBrowserDied(exception);
                return $"failed ({exception.Failure}): {exception.Message}";
            }
        }

        async Task<string> SubmitAsync(JsonElement arguments, CancellationToken ct)
        {
            if (accepted is not null)
            {
                return "rejected: a script was already accepted. Stop now.";
            }

            if (!TryGetScript(arguments, out var script))
            {
                return lastRejection = "rejected: pass the script as the 'script' argument.";
            }

            if (inputs is not null && MissingInputRead(script, inputs) is { } unread)
            {
                return lastRejection = $"rejected: {unread} Fix the script and submit again.";
            }

            if (!budget.TryCharge())
            {
                return lastRejection = "rejected: live run budget used";
            }

            string? fixtureNote = null;
            try
            {
                var run = await runner.RunScriptAsync(script, url, schema, inputs, timeout: null, ct).ConfigureAwait(false);
                var data = run.Data;
                blocked = null;
                var pageFixture = fixtures?.Capture(run.PageHtml);
                fixtureNote = fixtures?.CapturedNote(pageFixture);
                if (await CheckDecayedAsync(runner, script, url, schema, inputs, data, decayedPaths, qualityRules, ct).ConfigureAwait(false) is { } stillEmpty)
                {
                    return lastRejection = $"rejected: {stillEmpty} Fix the script and submit again.{fixtureNote}";
                }

                if (inputs is { HasValues: true } && await CheckSecondSampleAsync(runner, script, url, schema, inputs, data, AlternateInputs(arguments), ct).ConfigureAwait(false) is { } unchanged)
                {
                    return lastRejection = $"rejected: {unchanged} Fix the script and submit again.{fixtureNote}";
                }

                accepted = new AuthoredScript(script, data, Backend: run.Backend);
                fixtures?.Accepted(script, pageFixture, data);
                return "accepted";
            }
            catch (ScriptBrokenException exception) when (exception.Failure == ScriptFailure.Throttled)
            {
                blocked = exception;
                return lastRejection = BlockedMessage(exception);
            }
            catch (ScriptBrokenException exception)
            {
                blocked = null;
                DiscardIfBrowserDied(exception);
                return lastRejection = $"rejected ({exception.Failure}): {exception.Message} Fix the script and submit again.{fixtureNote ?? fixtures?.CapturedNote(fixtures.Capture(exception.PageHtml))}";
            }
        }

        void DiscardIfBrowserDied(ScriptBrokenException exception)
        {
            if (PooledScriptRunner.BrowserUnavailable(exception))
            {
                lease?.Discard();
            }
        }

        var mcpServers = new Dictionary<string, McpServerConfig>();
        if (_agents.SupportsMcpServers)
        {
            mcpServers[AgentBrowserMcp.ServerName] = await AgentBrowserMcp
                .CreateManagedServerConfigAsync(browser.Endpoint, $"sanare-{Guid.NewGuid():N}", cancellationToken)
                .ConfigureAwait(false);
        }

        List<HostTool> tools =
        [
            new HostTool(
                RunToolName,
                fixtures is null
                    ? "Run a draft script against the page and see its output or error."
                    : "Run a draft script on the captured fixtures offline, or against the live page when there are none (that costs a live run).",
                fixtures is null ? ScriptParameters : FixtureScriptParameters,
                Recorded(transcript, log, RunToolName, RunDraftAsync)),
            new HostTool(SubmitToolName, "Submit the final script. It is run live and accepted only if it works.", SubmitParameters, Recorded(transcript, log, SubmitToolName, SubmitAsync)),
        ];
        if (fixtures is not null)
        {
            tools.Add(new HostTool(AuthorFixtures.RunOnFixtureToolName, "Run a draft script offline on the captured pages, all of them or one fixture id. No network, no live run.", FixtureScriptParameters, Recorded(transcript, log, AuthorFixtures.RunOnFixtureToolName, RunOnFixtureAsync)));
            tools.Add(new HostTool(AuthorFixtures.CaptureToolName, "Load the live page once and keep it as a fixture. Costs one live run.", NoParameters, Recorded(transcript, log, AuthorFixtures.CaptureToolName, CaptureAsync)));
            tools.Add(new HostTool(AuthorFixtures.DiffToolName, "Run a draft offline on a fixture and compare its output with the baseline of the working script, field by field.", FixtureScriptParameters, Recorded(transcript, log, AuthorFixtures.DiffToolName, DiffAsync)));
        }

        var hostTools = tools.Select(tool => tool.Name).ToList();
        var agent = await _agents.CreateAsync(Instructions, mcpServers, tools, cancellationToken).ConfigureAwait(false);
        if (EnableOpenTelemetry)
        {
            agent = agent.AsBuilder().UseOpenTelemetry("Sanare").Build();
        }

        var prompt = BuildPrompt(url, schema, previousFailure, previousScript, decayedPaths, inputs) + fixtures?.PromptSection(MaxLiveRuns);
        transcript.Prompt(prompt);
        var response = await agent.RunAsync(prompt, cancellationToken: cancellationToken).ConfigureAwait(false);
        log.Response(response, hostTools);
        transcript.RecordResponse(response, hostTools);

        if (accepted is null && blocked is not null)
        {
            throw blocked;
        }

        return accepted is null
            ? throw new ScriptAuthoringException(
                $"The agent did not submit a working script for {url}. Last response: {response.Text}",
                lastRejection,
                transcript.Id)
            : accepted with { Usage = response.Usage, SessionId = transcript.Id };
    }

    private static Func<JsonElement, CancellationToken, Task<string>> Recorded(
        SessionTranscript transcript,
        AuthorLog log,
        string tool,
        Func<JsonElement, CancellationToken, Task<string>> handle) =>
        async (arguments, cancellationToken) =>
        {
            log.ToolCalled(tool, SessionTranscript.SourceHost);
            transcript.ToolCall(tool, arguments, SessionTranscript.SourceHost);
            var started = transcript.Now();
            string result;
            try
            {
                result = await handle(arguments, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                transcript.ToolResult(
                    tool,
                    exception.Message,
                    exception is OperationCanceledException ? SessionTranscript.ToolCancelled : SessionTranscript.ToolFailed,
                    transcript.ElapsedMs(started),
                    SessionTranscript.SourceHost);
                throw;
            }

            var outcome = SessionTranscript.ToolOutcome(result);
            log.ToolResult(tool, outcome);
            transcript.ToolResult(tool, result, outcome, transcript.ElapsedMs(started), SessionTranscript.SourceHost);
            if (TryGetScript(arguments, out var script))
            {
                transcript.Draft(tool, script, result == "accepted" ? "accepted" : outcome);
            }

            return result;
        };

    private static string BlockedMessage(ScriptBrokenException exception) =>
        $"blocked ({exception.Failure}): {exception.Message} This is the site rate limiting or blocking requests, not a problem with the script; stop and do not rewrite it.";

    // Each reference page costs a full script-host run, so a decay spread over many pages checks only the current page and the first few others.
    private const int MaxReferencePagesChecked = 3;

    // A reference page that cannot be run says nothing about the draft, so only a field left empty where the script ran rejects it.
    private static async Task<string?> CheckDecayedAsync(
        IScriptRunner runner,
        string script,
        Uri url,
        JsonElement schema,
        ScriptInputs? inputs,
        JsonElement currentData,
        IReadOnlyList<DecayedPath>? decayedPaths,
        QualityRules? qualityRules,
        CancellationToken cancellationToken)
    {
        var references = (decayedPaths ?? []).Where(path => path.ReferenceUrl is not null).GroupBy(path => path.ReferenceUrl!, StringComparer.Ordinal);
        foreach (var reference in references.OrderBy(group => group.Key == url.AbsoluteUri ? 0 : 1).Take(MaxReferencePagesChecked))
        {
            JsonElement data;
            if (reference.Key == url.AbsoluteUri)
            {
                data = currentData;
            }
            else
            {
                if (!Uri.TryCreate(reference.Key, UriKind.Absolute, out var referenceUri)
                    || referenceUri.Scheme is not ("http" or "https")
                    || !string.Equals(referenceUri.Host, url.Host, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    data = (await runner.RunScriptAsync(script, referenceUri, schema, inputs, timeout: null, cancellationToken).ConfigureAwait(false)).Data;
                }
                catch (ScriptBrokenException)
                {
                    continue;
                }
            }

            var quality = JsonSchemaChecker.Observe(data, schema, qualityRules);
            var fields = quality.Fields.ToDictionary(field => field.Path, StringComparer.Ordinal);
            var empty = new List<string>();
            var invalid = new List<string>();
            foreach (var path in reference.Select(path => path.Path))
            {
                if (!fields.TryGetValue(path, out var field) || field.Filled == 0)
                {
                    empty.Add(path);
                }
                else if (field.Valid - (field.Count - field.Filled) <= 0)
                {
                    invalid.Add(path);
                }
            }

            if (empty.Count > 0)
            {
                return $"{string.Join(", ", empty)} {(empty.Count == 1 ? "is" : "are")} still empty on {reference.Key}, where {(empty.Count == 1 ? "it was" : "they were")} last filled and valid.";
            }

            if (invalid.Count > 0)
            {
                return $"{string.Join(", ", invalid)} {(invalid.Count == 1 ? "is" : "are")} still filled only with invalid values on {reference.Key}, where {(invalid.Count == 1 ? "it was" : "they were")} last filled and valid.";
            }
        }

        return null;
    }

    internal static string BuildPrompt(
        Uri url,
        JsonElement schema,
        string? previousFailure,
        string? previousScript = null,
        IReadOnlyList<DecayedPath>? decayedPaths = null,
        ScriptInputs? inputs = null)
    {
        var prompt =
            $"Write an extraction script for {url}.\n\n" +
            $"JSON Schema of the data the script must return:\n{schema.GetRawText()}\n";
        if (inputs is { IsEmpty: false })
        {
            prompt += InputsPrompt(inputs);
        }

        if (previousFailure is null)
        {
            return prompt;
        }

        prompt += previousFailure.StartsWith(ScriptHealth.RejectionPrefix, StringComparison.Ordinal)
            ? $"\nThe previous script for this page still runs, but the application that uses its data rejected what it returned ({previousFailure}).\nIts selectors probably read the wrong elements or values; inspect the page again and make the script return correct data.\n"
            : decayedPaths is { Count: > 0 }
            ? $"\nThe previous script for this page still runs but extracts less, or worse, data than it used to: {previousFailure}\n" +
              "The script must fill these fields again. Each was last filled and valid on the reference page named; compare it with the current page to see what changed:\n" +
              string.Join('\n', decayedPaths.Select(path => path.ReferenceUrl is null ? $"- {path.Path}" : $"- {path.Path}: {path.ReferenceUrl}")) + "\n"
            : $"\nThe previous script for this page stopped working: {previousFailure}\nThe page has probably changed; inspect it again.\n";
        return previousScript is null
            ? prompt
            : prompt +
              $"\nThe script that broke:\n{previousScript}\n\nPatch it: keep the parts that still work and change only what the page change or the failure requires. " +
              "Write a new script only when most of it no longer applies.\n";
    }

    private static string? MissingInputRead(string script, ScriptInputs inputs)
    {
        if (inputs.HasValues && !ScriptCompiler.ReadsGlobal(script, "Inputs"))
        {
            return "the script never reads Inputs; read every value from Inputs instead of hard-coding the values you see today.";
        }

        return inputs.Files.Count > 0 && !ScriptCompiler.ReadsGlobal(script, "Files")
            ? $"the script never reads Files; attach the file input(s) {string.Join(", ", inputs.Files.Keys.Order(StringComparer.Ordinal).Select(name => $"'{name}'"))} with Files.AttachAsync(locator, name)."
            : null;
    }

    private static JsonElement? AlternateInputs(JsonElement arguments) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty("alternate_inputs", out var alternate)
        && alternate.ValueKind == JsonValueKind.Object
            ? alternate.Clone()
            : null;

    // A script that ignores its inputs passes with the caller's values, so it is run again with other valid ones and must answer differently.
    private static async Task<string?> CheckSecondSampleAsync(
        IScriptRunner runner,
        string script,
        Uri url,
        JsonElement schema,
        ScriptInputs inputs,
        JsonElement firstData,
        JsonElement? alternate,
        CancellationToken cancellationToken)
    {
        var inputSchema = ScriptInputSignature.InputSchema(inputs);
        var fromAgent = alternate is { } supplied
            && !JsonElement.DeepEquals(supplied, inputs.Values)
            && JsonSchemaChecker.Check(supplied, inputSchema).Count == 0;
        var values = fromAgent ? alternate!.Value : ScriptInputSignature.Derive(inputs.Values, inputSchema);
        if (JsonElement.DeepEquals(values, inputs.Values) || JsonSchemaChecker.Check(values, inputSchema).Count > 0)
        {
            return null;
        }

        var second = new ScriptInputs(values, inputs.Schema);
        foreach (var (name, file) in inputs.Files)
        {
            second.Files[name] = file;
        }

        JsonElement secondData;
        try
        {
            secondData = (await runner.RunScriptAsync(script, url, schema, second, timeout: null, cancellationToken).ConfigureAwait(false)).Data;
        }
        catch (ScriptBrokenException exception) when (exception.Failure != ScriptFailure.Throttled)
        {
            // A mechanically derived sample may simply not exist on the page, so only the agent's own values can reject the script.
            return fromAgent
                ? $"the script failed ({exception.Failure}) with your alternate_inputs {values.GetRawText()}: {exception.Message}"
                : null;
        }

        return JsonElement.DeepEquals(firstData, secondData)
            ? $"the script returned the same data for the inputs {inputs.Values.GetRawText()} and {values.GetRawText()}; read the values from Inputs so the result follows them. If these values do not change the page, pass alternate_inputs with values that do."
            : null;
    }

    private static string InputsPrompt(ScriptInputs inputs)
    {
        var prompt =
            "\nThe script is run with caller inputs, so one script must serve every valid value of them.\n" +
            $"JSON Schema of the Inputs global:\n{ScriptInputSignature.InputSchema(inputs).GetRawText()}\n" +
            $"Inputs for this run:\n{inputs.Values.GetRawText()}\n" +
            "Read every value from Inputs, drive the page with it and never hard-code today's values. Pass alternate_inputs to submit_script with other valid values that change the result.\n";
        return inputs.Files.Count == 0
            ? prompt
            : prompt +
              "Files the caller provided, attached by name with Files.AttachAsync(locator, name):\n" +
              string.Join('\n', inputs.Files.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"- {pair.Key}: {pair.Value.FileName}, {pair.Value.MimeType}, {pair.Value.Content.Length} bytes")) + "\n";
    }

    private static string? GetFixture(JsonElement arguments) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty("fixture", out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool TryGetScript(JsonElement arguments, out string script)
    {
        script = arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty("script", out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? ""
                : "";
        return !string.IsNullOrWhiteSpace(script);
    }

    internal const string Instructions =
        """
        You write C# Playwright scripts that extract structured data from a web page. The script will later run many
        times without you, so it must be robust and must not depend on values you see today.

        Steps:
        1. Open the page with the agent-browser tools and inspect its structure (snapshot, or read the HTML via eval).
        2. Write a script and try it with run_script. Fix it until the output is right.
        3. Submit the final script with submit_script, exactly once.

        The script is a C# script body (no class, no Main). These globals are available:
          IPage Page                  - a fresh Microsoft.Playwright page; navigate it yourself
          string Url                  - the URL to extract from
          CancellationToken CancellationToken
          ScriptHttp Http             - Http.GetJsonAsync(url) sends a GET (http or https only) and returns HttpJson with
                                        int Status and JsonElement Body; it shares the page's cookies
          Http.GetPdfTextAsync(url)   - returns PdfText with string Text (one line per row of text, the cells of a table row
                                        separated by a tab, pages separated by a blank line) and IReadOnlyList<string> Pages;
                                        use it when the page links a PDF whose text holds the data. It fails on a PDF over
                                        10 MB and on one without a text layer (a scan), so never expect text from an image
          JsonElement Inputs          - the caller's input values, a JSON object ({} without inputs); read every value the
                                        page depends on from here, never hard-code the values you see today
          ScriptFiles Files           - the caller's files: Files.Names, and await Files.AttachAsync(Page.Locator("input[type=file]"), "name")
                                        attaches one by name to a file input; Page.SetInputFilesAsync and every other file
                                        or download API stay blocked
        Imported namespaces: System, System.Collections.Generic, System.Globalization, System.Linq, System.Text.Json,
        System.Text.RegularExpressions, System.Threading.Tasks, Microsoft.Playwright.
        The script must end by returning the result as a JSON string matching the schema, for example:

          await Page.GotoAsync(Url);
          var title = await Page.TitleAsync();
          var heading = await Page.Locator("h1").First.TextContentAsync();
          return JsonSerializer.Serialize(new Dictionary<string, object?>
          {
              ["title"] = title,
              ["heading"] = heading?.Trim(),
          });

        Rules:
        - Use exactly the property names from the schema. Return null for a field the page does not show; never guess.
        - Every field not listed in a "required" array of the schema is nullable. A required field must be filled: not
          null, not blank, not an empty list. A script that leaves one empty is rejected, so find where the page shows it.
        - Prefer stable selectors: semantic tags, ids, labels and visible text patterns, not long CSS chains.
        - Parse numbers and booleans in the script (CultureInfo.InvariantCulture) so the JSON types match the schema.
        - Use locator.CountAsync() before reading optional elements, so a missing element yields null, not an error.
        - If the page's own network traffic shows a JSON endpoint that returns the data (watch the requests the page makes
          while it loads), prefer Http.GetJsonAsync on it over driving the UI. Load the page first when the endpoint needs
          the cookies it sets. Http.GetJsonAsync is GET and JSON only and answers over 2 MB fail; Http.GetPdfTextAsync is the only
          way to read a linked document (read the link's href from the page, resolve it against Url, parse the rows with
          Regex); both are rate limited like page loads, so call them sparingly. The result must still fill every required field.
        - Only use Page, Http and the imported text, JSON, regex, LINQ and collection APIs. Anything else (files, processes,
          other network access such as HttpClient or Page.APIRequest, reflection, Environment, Type, Console, dynamic,
          unsafe code, #r/#load) is rejected when the script is compiled.
        - Page loads are rate limited per site. If a page or run_script reports 429 Too Many Requests, 403 Forbidden or
          a 5xx error, do not reload at once: wait the seconds the page advises (otherwise 10) with the agent-browser
          wait tool, then try again, at most three times. Such an error says nothing about whether your script works.
        """;
}

/// <summary>A field a script fills less often than it used to, and a page where it was last filled and valid.</summary>
/// <param name="Path">The path of the field, as in <see cref="PathHealth.Path"/>.</param>
/// <param name="ReferenceUrl">The newest page where the field was filled and valid, or <see langword="null"/> when none is known.</param>
internal sealed record DecayedPath(string Path, string? ReferenceUrl);

/// <summary>A script that passed verification, with the data it extracted when it was accepted.</summary>
/// <param name="Script">The script source.</param>
/// <param name="SampleData">The data the script extracted when it was accepted.</param>
/// <param name="Usage">The model usage of the authoring run, when the harness reports it.</param>
/// <param name="Backend">The browser backend that served the page when the script was accepted.</param>
/// <param name="SessionId">The id of the authoring run, which names its transcript and is stored in the script's commit; see <see cref="SessionLog"/>.</param>
public sealed record AuthoredScript(string Script, JsonElement SampleData, UsageDetails? Usage = null, BrowserBackend? Backend = null, string? SessionId = null);

/// <summary>Thrown when the agent finishes without submitting a script that works.</summary>
public sealed class ScriptAuthoringException : InvalidOperationException
{
    /// <summary>Initializes a new instance of the <see cref="ScriptAuthoringException"/> class.</summary>
    public ScriptAuthoringException(string message, string? lastRejection = null, string? sessionId = null)
        : base(message)
    {
        LastRejection = lastRejection;
        SessionId = sessionId;
    }

    /// <summary>Gets why the agent's last submission was rejected, if it submitted one.</summary>
    public string? LastRejection { get; }

    /// <summary>Gets the id of the failed run, which names its transcript when one was recorded; see <see cref="SessionLog"/>.</summary>
    public string? SessionId { get; }
}
