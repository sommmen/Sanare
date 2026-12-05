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
/// Each run happens in its own <c>Sanare.ScriptHost</c> process, which compiles the script and attaches to the browser
/// over CDP. Playwright cannot attach to Camoufox, so for a <see cref="CamoufoxBrowserSession"/> the host launches a
/// second Camoufox through Playwright's Firefox launcher instead, with the same build, fingerprint settings and
/// throttle extension, so its navigations still pass through the session's rate limiter. The process gets a scrubbed environment (no API keys or tokens), an empty working directory and nothing but
/// the browser endpoint, and is killed with its children when the run times out or is cancelled, so a script that ignores
/// its <see cref="CancellationToken"/> cannot outlive the run. <see cref="Compile"/> additionally refuses anything outside
/// an allow-list of page, text, JSON and collection APIs. The process still runs as the current user, so this limits what
/// a script can reach and for how long but is not an operating-system sandbox; still only run scripts this application
/// wrote or a person reviewed.
/// </remarks>
public sealed class PlaywrightScriptRunner(IBrowserSession browser) : IAsyncDisposable
{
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
    /// <param name="expectedFields">
    /// Paths the script filled when it was verified. A run that leaves any of them empty counts as broken, because a
    /// partly changed page otherwise yields quietly incomplete data.
    /// </param>
    /// <param name="timeout">How long the script may run; <see cref="DefaultTimeout"/> when omitted.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <remarks>
    /// A property the schema lists in <c>required</c> must be present and filled: not <c>null</c>, not a blank string and
    /// not an empty array. A missing key fails as <see cref="ScriptFailure.InvalidOutput"/>, an empty value as
    /// <see cref="ScriptFailure.RequiredFieldEmpty"/>.
    /// </remarks>
    /// <exception cref="ScriptBrokenException">The script no longer produces data for the schema.</exception>
    public Task<JsonElement> RunAsync(
        string script,
        Uri url,
        JsonElement schema,
        IReadOnlyCollection<string>? expectedFields = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(script, url, schema, expectedFields, optionalPaths: null, timeout, cancellationToken);

    internal async Task<JsonElement> RunAsync(
        string script,
        Uri url,
        JsonElement schema,
        IReadOnlyCollection<string>? expectedFields,
        IReadOnlyCollection<string>? optionalPaths,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(script);
        ArgumentNullException.ThrowIfNull(url);

        var output = await ExecuteAsync(script, url, timeout ?? DefaultTimeout, cancellationToken).ConfigureAwait(false);
        return Validate(output, schema, expectedFields, optionalPaths);
    }

    internal static JsonElement Validate(
        string? output,
        JsonElement schema,
        IReadOnlyCollection<string>? expectedFields = null,
        IReadOnlyCollection<string>? optionalPaths = null)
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

        var emptyRequired = JsonSchemaChecker.EmptyRequired(result, schema, optionalPaths);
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

        if (expectedFields is { Count: > 0 })
        {
            var missing = expectedFields.Except(JsonSchemaChecker.FilledPaths(result), StringComparer.Ordinal).ToList();
            if (missing.Count > 0)
            {
                throw new ScriptBrokenException(
                    ScriptFailure.MissingFields,
                    $"Fields the script filled when it was written are now empty: {string.Join(", ", missing)}. Part of the page probably changed.");
            }
        }

        return result;
    }

    private async Task<string?> ExecuteAsync(string script, Uri url, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var request = await CreateRequestAsync(script, url, timeout, cancellationToken).ConfigureAwait(false);
        var response = await ScriptProcess.RunAsync(request, timeout, cancellationToken).ConfigureAwait(false);

        if (response.Failure is { } failure)
        {
            ThrowIfThrottled(response);
            throw new ScriptBrokenException(failure switch
            {
                HostFailure.Compilation => ScriptFailure.Compilation,
                HostFailure.Timeout => ScriptFailure.Timeout,
                _ => ScriptFailure.Runtime,
            }, response.Message ?? "The script failed.");
        }

        ThrowIfThrottled(response);
        return response.Output;
    }

    private async Task<ScriptRequest> CreateRequestAsync(string script, Uri url, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var milliseconds = (int)Math.Min(timeout.TotalMilliseconds, int.MaxValue);
        switch (browser)
        {
            case CamoufoxBrowserSession camoufox:
                var launch = await camoufox.GetScriptLaunchOptionsAsync(cancellationToken).ConfigureAwait(false);
                return new ScriptRequest(
                    null,
                    url.ToString(),
                    script,
                    milliseconds,
                    new FirefoxLaunch(launch.ExecutablePath, launch.Headless, launch.Env, launch.Prefs, camoufox.GateUri.ToString()));
            case { Protocol: BrowserProtocol.Cdp }:
                return new ScriptRequest(browser.Endpoint.ToString(), url.ToString(), script, milliseconds);
            default:
                throw new NotSupportedException(
                    $"Extraction scripts need a CDP browser or CamoufoxBrowserSession; {browser.GetType().Name} speaks {browser.Protocol}, which Playwright cannot attach to. Use CloakBrowser, Scrapling, Camoufox or an external Chromium.");
        }
    }

    // A 429, 403 or 5xx page holds none of the data, so judging the output would misreport a working script as broken.
    private static void ThrowIfThrottled(ScriptResponse response)
    {
        if (response.NavigationStatus is { } status && HostRateLimiter.IsThrottleStatus(status))
        {
            throw new ScriptBrokenException(
                ScriptFailure.Throttled,
                $"The site answered {status} for {response.NavigationUrl}; it is rate limiting or failing, so try again later.");
        }
    }

    /// <summary>Does nothing; every run owns and ends its own host process.</summary>
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
