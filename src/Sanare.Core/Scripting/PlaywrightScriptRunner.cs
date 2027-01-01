using System.Text.Json;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Throttling;
using Sanare.ScriptHost;

namespace Sanare.Core.Scripting;

/// <summary>
/// Runs C# Playwright extraction scripts in the stealth browser, with no model involved. A script is a C# script body
/// that uses <see cref="ScriptGlobals"/> and returns the extracted data as a JSON string.
/// </summary>
/// <remarks>
/// <para>
/// Each run happens in its own <c>Sanare.ScriptHost</c> process, which compiles the script and attaches to the browser
/// over CDP. Playwright cannot attach to Camoufox, so for a <see cref="CamoufoxBrowserSession"/> the host launches a
/// second Camoufox through Playwright's Firefox launcher instead, with the same build, fingerprint settings and
/// throttle extension, so its navigations still pass through the session's rate limiter. The process gets a scrubbed environment (no API keys or tokens), an empty working directory and nothing but
/// the browser endpoint, and is killed with its children when the run times out or is cancelled, so a script that ignores
/// its <see cref="CancellationToken"/> cannot outlive the run. <see cref="Compile"/> additionally refuses anything outside
/// an allow-list of page, text, JSON and collection APIs. The process still runs as the current user, so this limits what
/// a script can reach and for how long but is not an operating-system sandbox; still only run scripts this application
/// wrote or a person reviewed.
/// </para>
/// <para>
/// A page that answers 429, 403 or a 5xx ends the run as <see cref="ScriptFailure.Throttled"/>. A challenge page served with
/// a 200 is only found when an <see cref="IChallengeDetector"/> is given: it judges the page the script ended on, and a
/// detected challenge pauses the host in the browser's <see cref="HostRateLimiter"/> like a 429 and ends the run as
/// <see cref="ScriptFailure.Throttled"/> too, so it is never mistaken for a changed page that the agent should repair.
/// The exception then reports the page in <see cref="ScriptBrokenException.ChallengeUrl"/>, which is what lets an
/// <see cref="EscalatingScriptRunner"/> retry the run on the next browser backend.
/// </para>
/// <para>
/// A script may also call <c>Http.GetJsonAsync(url)</c> (GET, JSON only) or <c>Http.GetPdfTextAsync(url)</c> (GET, the text of a PDF). Playwright's request API runs in the driver, not
/// in the browser, so the browser's navigation interception never sees it; the host process therefore asks this runner
/// before and after each call. The call waits for its host's turn on the <see cref="RateLimiter"/> and is counted there,
/// its status is recorded, and a 429, 403, 5xx or challenge body pauses the host and ends the run as
/// <see cref="ScriptFailure.Throttled"/>. Without a limiter (a browser that is not throttled and none passed in) calls are not paced,
/// but a throttle status or challenge still ends the run as throttled.
/// </para>
/// </remarks>
public sealed class PlaywrightScriptRunner(IBrowserSession browser, IChallengeDetector? challengeDetector = null, HostRateLimiter? rateLimiter = null) : IScriptRunner
{
    /// <summary>Gets the detector that recognises a challenge page served with a 200, or <see langword="null"/> when none is applied.</summary>
    public IChallengeDetector? ChallengeDetector { get; } = challengeDetector;

    /// <summary>
    /// Gets the limiter that a detected challenge pauses: the one given to the constructor, otherwise the one the
    /// browser session paces its navigations with, or <see langword="null"/> for a browser that is not throttled.
    /// </summary>
    public HostRateLimiter? RateLimiter { get; } = rateLimiter ?? LimiterOf(browser);

    /// <summary>The time a script may take before it counts as broken.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Compiles <paramref name="script"/> and returns the compiler errors, or the APIs it may not use, empty when it is
    /// ready to run.
    /// </summary>
    public static IReadOnlyList<string> Compile(string script) => ScriptCompiler.Compile(script);

    /// <summary>Runs <paramref name="script"/> against <paramref name="url"/> and returns its output checked against <paramref name="schema"/>.</summary>
    /// <param name="script">The script source.</param>
    /// <param name="url">The page to extract from.</param>
    /// <param name="schema">The JSON Schema the output must match.</param>
    /// <param name="timeout">How long the script may run; <see cref="DefaultTimeout"/> when omitted.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <remarks>
    /// A property the schema lists in <c>required</c> must be present and filled: not <c>null</c>, not a blank string and
    /// not an empty array. A missing key fails as <see cref="ScriptFailure.InvalidOutput"/>, an empty value as
    /// <see cref="ScriptFailure.RequiredFieldEmpty"/>.
    /// </remarks>
    /// <exception cref="ScriptBrokenException">The script no longer produces data for the schema.</exception>
    public async Task<JsonElement> RunAsync(
        string script,
        Uri url,
        JsonElement schema,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var run = await RunScriptAsync(script, url, schema, timeout, cancellationToken).ConfigureAwait(false);
        return run.Data;
    }

    /// <summary>Runs <paramref name="script"/> against <paramref name="url"/> and returns its output checked against <paramref name="schema"/>, with the backend of this runner's browser.</summary>
    /// <inheritdoc cref="RunAsync" path="/param"/>
    /// <exception cref="ScriptBrokenException">The script no longer produces data for the schema, or the site blocked it.</exception>
    public Task<ScriptRun> RunScriptAsync(
        string script,
        Uri url,
        JsonElement schema,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        RunScriptAsync(script, url, schema, null, timeout, cancellationToken);

    /// <summary>Runs <paramref name="script"/> with <paramref name="inputs"/> available to it as <c>Inputs</c> and <c>Files</c>, and returns its output checked against <paramref name="schema"/>.</summary>
    /// <param name="script">The script source.</param>
    /// <param name="url">The page to extract from.</param>
    /// <param name="schema">The JSON Schema the output must match.</param>
    /// <param name="inputs">The inputs of the run, or <see langword="null"/> for none; validated before any browser is touched.</param>
    /// <param name="timeout">How long the script may run; <see cref="DefaultTimeout"/> when omitted.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <exception cref="ScriptInputException"><paramref name="inputs"/> are invalid, for example a file over <see cref="ScriptInputs.MaxFileBytes"/>.</exception>
    /// <exception cref="ScriptBrokenException">The script no longer produces data for the schema, or the site blocked it.</exception>
    public async Task<ScriptRun> RunScriptAsync(
        string script,
        Uri url,
        JsonElement schema,
        ScriptInputs? inputs,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(script);
        ArgumentNullException.ThrowIfNull(url);
        inputs?.Validate();

        var (output, html) = await ExecuteAsync(script, url, inputs, timeout ?? DefaultTimeout, cancellationToken).ConfigureAwait(false);
        try
        {
            return new ScriptRun(Validate(output, schema), BrowserLauncher.BackendOf(browser)) { PageHtml = html };
        }
        catch (ScriptBrokenException exception)
        {
            exception.PageHtml = html;
            throw;
        }
    }

    /// <summary>
    /// Runs <paramref name="script"/> against a recorded page with no network and returns its output checked against <paramref name="schema"/>,
    /// with how many other browser requests were refused.
    /// </summary>
    /// <param name="script">The script source.</param>
    /// <param name="fixture">The recorded page, and the same-origin responses it may fetch.</param>
    /// <param name="schema">The JSON Schema the output must match.</param>
    /// <param name="inputs">The inputs of the run, or <see langword="null"/> for none.</param>
    /// <param name="timeout">How long the script may run; <see cref="DefaultTimeout"/> when omitted.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <remarks>
    /// <para>
    /// The browser answers the navigation to <see cref="FixtureReplay.Url"/> and the listed responses from memory and aborts every other request,
    /// so no HTTP request reaches the network, and service workers and WebSockets are blocked. A script that navigates elsewhere or calls <c>Http</c>
    /// fails as <see cref="ScriptFailure.FixtureNetworkBlocked"/>, even when it catches the error, and page-level routing is refused when the script compiles.
    /// A redirect is not followed. This is route-level isolation in the browser, not an operating-system network namespace: connections the browser opens without a
    /// request, such as <c>preconnect</c> and <c>dns-prefetch</c> hints in the page or WebRTC, are not intercepted and not counted.
    /// </para>
    /// <para>
    /// Nothing is paced, counted or recorded in a rate limiter and no challenge is looked for: the run never touches the network. It needs a
    /// Chromium over CDP; a <see cref="CamoufoxBrowserSession"/>, Lightpanda or any BiDi browser is refused.
    /// </para>
    /// <para>
    /// A session's <see cref="BrowserThrottle"/> (CloakBrowser, Scrapling) is left attached: measured on a real Chromium, a fixture answered by the
    /// context route is never seen by it, even while its host is paused, so it neither delays the replay nor changes the limiter's statistics. The
    /// browser's other interceptors, such as an extension of an external browser, are not controlled.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="fixture"/> is invalid, for example a response of another origin or a duplicate URL.</exception>
    /// <exception cref="ScriptInputException"><paramref name="inputs"/> are invalid.</exception>
    /// <exception cref="NotSupportedException">The browser cannot replay a fixture in isolation.</exception>
    /// <exception cref="ScriptBrokenException">The script failed, tried to leave the fixture, or produced output that does not match <paramref name="schema"/>.</exception>
    public async Task<FixtureRun> RunOnFixtureAsync(
        string script,
        FixtureReplay fixture,
        JsonElement schema,
        ScriptInputs? inputs = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(script);
        ArgumentNullException.ThrowIfNull(fixture);
        fixture.Validate();
        inputs?.Validate();
        var limit = timeout ?? DefaultTimeout;
        var request = CreateFixtureRequest(script, fixture, inputs, limit);

        var response = await ScriptProcess.RunAsync(request, new ScriptHttpBroker(null, null), limit, cancellationToken).ConfigureAwait(false);
        return ToFixtureRun(response, schema);
    }

    internal static FixtureRun ToFixtureRun(ScriptResponse response, JsonElement schema)
    {
        if (response.OfflineBlocked)
        {
            throw new ScriptBrokenException(
                ScriptFailure.FixtureNetworkBlocked,
                $"{ScriptBrokenException.FixtureNetworkBlockedMessage}: the script navigated away from the fixture or made an Http call, which needs the network.",
                abortedRequests: response.AbortedRequests);
        }

        if (response.Failure is { } failure)
        {
            throw new ScriptBrokenException(failure switch
            {
                HostFailure.Compilation => ScriptFailure.Compilation,
                HostFailure.Timeout => ScriptFailure.Timeout,
                _ => ScriptFailure.Runtime,
            }, response.Message ?? "The script failed.", abortedRequests: response.AbortedRequests);
        }

        try
        {
            return new FixtureRun(Validate(response.Output, schema), response.AbortedRequests);
        }
        catch (ScriptBrokenException exception)
        {
            throw new ScriptBrokenException(exception.Failure, exception.Message, exception.InnerException, abortedRequests: response.AbortedRequests);
        }
    }

    internal static JsonElement Validate(string? output, JsonElement schema)
    {
        JsonElement result;
        try
        {
            using var document = JsonDocument.Parse(output ?? "");
            result = document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            throw new ScriptBrokenException(ScriptFailure.InvalidOutput, $"The script did not return JSON: {exception.Message}", exception);
        }

        var problems = JsonSchemaChecker.Check(result, schema);
        if (problems.Count > 0)
        {
            throw new ScriptBrokenException(
                ScriptFailure.InvalidOutput,
                $"The script's output does not match the schema:\n{string.Join('\n', problems)}");
        }

        var emptyRequired = JsonSchemaChecker.EmptyRequired(result, schema);
        if (emptyRequired.Count > 0)
        {
            throw new ScriptBrokenException(
                ScriptFailure.RequiredFieldEmpty,
                $"Required fields are empty: {string.Join(", ", emptyRequired)}. The page probably changed, or the script does not read them.");
        }

        if (JsonSchemaChecker.IsEmpty(result))
        {
            throw new ScriptBrokenException(ScriptFailure.NoData, "The script ran but extracted no data; its selectors probably no longer match the page.");
        }


        return result;
    }

    private async Task<(string? Output, string? Html)> ExecuteAsync(string script, Uri url, ScriptInputs? inputs, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var request = await CreateRequestAsync(script, url, inputs, timeout, cancellationToken).ConfigureAwait(false);
        var throttleResponsesBefore = RateLimiter?.GetAllStatistics();
        var pausedBefore = RateLimiter is not null && LimiterOf(browser) == RateLimiter && RateLimiter.Cooldown(url) > RateLimiter.Options.MaxHold;
        var broker = new ScriptHttpBroker(RateLimiter, ChallengeDetector);
        var response = await ScriptProcess.RunAsync(request, broker, timeout, cancellationToken).ConfigureAwait(false);
        // A browser that holds a paused host answers locally with a 429 the site never sent, which must not extend the pause.
        var reportThrottleStatus = RateLimiter is not null && throttleResponsesBefore is not null && !pausedBefore && !ThrottleResponseRecorded(throttleResponsesBefore, Snapshot(response)?.Url);

        // A blocked HTTP call ends the run whatever the script made of the exception, so it is never repaired as a script bug.
        if (broker.Blocked is { } blocked)
        {
            throw new ScriptBrokenException(ScriptFailure.Throttled, blocked, challengeUrl: broker.ChallengeUrl, challengeToken: broker.ChallengeToken);
        }

        if (response.Failure is { } failure)
        {
            ThrowIfBlocked(Snapshot(response), ChallengeDetector, RateLimiter, reportThrottleStatus);
            throw new ScriptBrokenException(failure switch
            {
                HostFailure.Compilation => ScriptFailure.Compilation,
                HostFailure.Timeout => ScriptFailure.Timeout,
                _ => ScriptFailure.Runtime,
            }, response.Message ?? "The script failed.") { PageHtml = response.PageHtml };
        }

        ThrowIfBlocked(Snapshot(response), ChallengeDetector, RateLimiter, reportThrottleStatus);
        return (response.Output, response.PageHtml);
    }

    private async Task<ScriptRequest> CreateRequestAsync(string script, Uri url, ScriptInputs? inputs, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var shared = CreateRequest(script, url, inputs, timeout);
        var values = shared.Inputs;
        var files = shared.Files;
        var milliseconds = shared.TimeoutMilliseconds;
        switch (browser)
        {
            case CamoufoxBrowserSession camoufox:
                var launch = await camoufox.GetScriptLaunchOptionsAsync(cancellationToken).ConfigureAwait(false);
                return new ScriptRequest(
                    null,
                    url.ToString(),
                    script,
                    milliseconds,
                    new FirefoxLaunch(launch.ExecutablePath, launch.Headless, launch.Env, launch.Prefs, camoufox.GateUri.ToString()),
                    InspectNavigation,
                    Inputs: values,
                    Files: files,
                    CaptureHtml: true);
            case { Protocol: BrowserProtocol.Cdp }:
                // The script host paces a Lightpanda page itself, so it attaches past the proxy that paces agent-browser.
                var endpoint = browser is LightpandaBrowserSession lightpanda ? lightpanda.DirectEndpoint : browser.Endpoint;
                return new ScriptRequest(endpoint.ToString(), url.ToString(), script, milliseconds, InspectNavigation: InspectNavigation, PaceNavigations: browser is LightpandaBrowserSession, Inputs: values, Files: files, CaptureHtml: true);
            default:
                throw new NotSupportedException(
                    $"Extraction scripts need a CDP browser or CamoufoxBrowserSession; {browser.GetType().Name} speaks {browser.Protocol}, which Playwright cannot attach to. Use CloakBrowser, Scrapling, Camoufox or an external Chromium.");
        }
    }

    private ScriptRequest CreateFixtureRequest(string script, FixtureReplay fixture, ScriptInputs? inputs, TimeSpan timeout)
    {
        if (browser is CamoufoxBrowserSession or LightpandaBrowserSession || browser.Protocol != BrowserProtocol.Cdp)
        {
            throw new NotSupportedException(
                $"Fixture replay needs a Chromium over CDP; {browser.GetType().Name} ({browser.Protocol}) cannot replay a fixture in isolation. Use CloakBrowser, Scrapling or an external Chromium.");
        }

        var live = CreateRequest(script, fixture.Url, inputs, timeout);
        var payload = new FixturePayload(
            fixture.Url.AbsoluteUri,
            fixture.Html,
            fixture.Responses is { Count: > 0 } responses
                ? [.. responses.Select(response => new FixtureResponsePayload(response.Url.AbsoluteUri, response.ContentType, response.Status, response.Body))]
                : null);
        return new ScriptRequest(browser.Endpoint.ToString(), fixture.Url.AbsoluteUri, script, live.TimeoutMilliseconds, Inputs: live.Inputs, Files: live.Files, Fixture: payload);
    }

    private static ScriptRequest CreateRequest(string script, Uri url, ScriptInputs? inputs, TimeSpan timeout)
    {
        JsonElement? values = inputs is { IsEmpty: false } ? inputs.Values : null;
        IReadOnlyList<ScriptFilePayload>? files = inputs is { Files.Count: > 0 }
            ? [.. inputs.Files.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new ScriptFilePayload(pair.Key, pair.Value.FileName, pair.Value.MimeType, pair.Value.Content))]
            : null;
        return new ScriptRequest(null, url.AbsoluteUri, script, (int)Math.Min(timeout.TotalMilliseconds, int.MaxValue), Inputs: values, Files: files);
    }

    private bool InspectNavigation => ChallengeDetector is not null || RateLimiter is not null;

    // A limiter given for a browser that does not pace its own navigations never hears of a 429, which shows as no new throttle response during the run.
    private bool ThrottleResponseRecorded(IReadOnlyDictionary<string, HostStatistics> before, Uri? url)
    {
        if (url is null || RateLimiter is null)
        {
            return false;
        }

        var previous = before.TryGetValue(HostRateLimiter.HostKey(url), out var statistics) ? statistics : HostStatistics.Empty;
        return RateLimiter.GetStatistics(url).ThrottleResponses.Values.Sum() != previous.ThrottleResponses.Values.Sum();
    }

    private static HostRateLimiter? LimiterOf(IBrowserSession browser) => browser switch
    {
        CamoufoxBrowserSession camoufox => camoufox.RateLimiter,
        CloakBrowserSession { Throttle: { } throttle } => throttle.Limiter,
        ScraplingBrowserSession { Throttle: { } throttle } => throttle.Limiter,
        LightpandaBrowserSession lightpanda => lightpanda.RateLimiter,
        _ => null,
    };

    private static NavigationSnapshot? Snapshot(ScriptResponse response) =>
        response.NavigationStatus is { } status && Uri.TryCreate(response.NavigationUrl, UriKind.Absolute, out var url)
            ? new NavigationSnapshot(url, status, new Dictionary<string, string>(response.NavigationHeaders ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase), response.PageTitle, response.PageText)
            : null;

    // A 429, 403 or 5xx page, or a challenge page behind a 200, holds none of the data, so judging the output would misreport a working script as broken.
    internal static void ThrowIfBlocked(NavigationSnapshot? navigation, IChallengeDetector? detector, HostRateLimiter? limiter, bool recordThrottleStatus = false)
    {
        if (navigation is null)
        {
            return;
        }

        if (HostRateLimiter.IsThrottleStatus(navigation.Status))
        {
            if (recordThrottleStatus)
            {
                navigation.Headers.TryGetValue("retry-after", out var retryAfter);
                limiter?.RecordResponse(navigation.Url, navigation.Status, retryAfter);
            }

            throw new ScriptBrokenException(
                ScriptFailure.Throttled,
                $"The site answered {navigation.Status} for {navigation.Url}; it is rate limiting or failing, so try again later.");
        }

        if (detector?.Detect(navigation) is { } reason)
        {
            navigation.Headers.TryGetValue("retry-after", out var challengeRetryAfter);
            long? challengeToken = null;
            if (limiter is not null)
            {
                limiter.RecordChallengeWithToken(navigation.Url, challengeRetryAfter, out var token);
                challengeToken = token;
            }

            throw new ScriptBrokenException(
                ScriptFailure.Throttled,
                $"The site answered {navigation.Status} for {navigation.Url} but served a challenge page instead of content ({reason}); it is blocking requests, so try again later.",
                challengeUrl: navigation.Url,
                challengeToken: challengeToken);
        }
    }

    /// <summary>Does nothing; every run owns and ends its own host process.</summary>
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
