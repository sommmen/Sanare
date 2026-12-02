using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Microsoft.Playwright;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Throttling;

namespace Sanare.Core.Scripting;

/// <summary>
/// Runs C# Playwright extraction scripts in the stealth browser, with no model involved. A script is a C# script body
/// that uses <see cref="ScriptGlobals"/> and returns the extracted data as a JSON string.
/// </summary>
/// <remarks>
/// Scripts run in-process. <see cref="Compile"/> refuses anything outside an allow-list of page, text, JSON and
/// collection APIs (no file, process, network, reflection or environment access, no <c>#r</c>/<c>#load</c>), but this is
/// not a sandbox, so still only run scripts this application wrote.
/// A timeout abandons the wait but cannot stop a script that ignores its <see cref="CancellationToken"/>, such as a CPU
/// loop or a blocking call; it keeps running on a pool thread until it returns, while its browser context is closed.
/// </remarks>
public sealed class PlaywrightScriptRunner(IBrowserSession browser) : IAsyncDisposable
{
    private readonly PlaywrightConnection _connection = new(browser);

    /// <summary>The time a script may take before it counts as broken.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    private static readonly ScriptOptions Options = ScriptOptions.Default
        .AddReferences(typeof(IPage).Assembly, typeof(JsonSerializer).Assembly, typeof(Enumerable).Assembly)
        .AddImports(
            "System",
            "System.Collections.Generic",
            "System.Globalization",
            "System.Linq",
            "System.Text.Json",
            "System.Text.RegularExpressions",
            "System.Threading.Tasks",
            "Microsoft.Playwright");

    private const int MaxCachedScripts = 64;

    private static readonly ConcurrentDictionary<string, Script<string>> Compiled = new(StringComparer.Ordinal);

    /// <summary>
    /// Compiles <paramref name="script"/> and returns the compiler errors, or the APIs it may not use, empty when it is
    /// ready to run.
    /// </summary>
    public static IReadOnlyList<string> Compile(string script)
    {
        var prepared = Prepare(script);
        var errors = prepared.Compile()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(diagnostic => diagnostic.ToString())
            .ToList();
        return errors.Count > 0 ? errors : ScriptGuard.Check(prepared.GetCompilation());
    }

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
    /// <exception cref="ScriptBrokenException">The script no longer produces data for the schema.</exception>
    public async Task<JsonElement> RunAsync(
        string script,
        Uri url,
        JsonElement schema,
        IReadOnlyCollection<string>? expectedFields = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(script);
        ArgumentNullException.ThrowIfNull(url);

        var errors = Compile(script);
        if (errors.Count > 0)
        {
            throw new ScriptBrokenException(ScriptFailure.Compilation, $"The script does not compile:\n{string.Join('\n', errors)}");
        }

        var output = await ExecuteAsync(script, url, timeout ?? DefaultTimeout, cancellationToken).ConfigureAwait(false);
        return Validate(output, schema, expectedFields);
    }

    internal static JsonElement Validate(string? output, JsonElement schema, IReadOnlyCollection<string>? expectedFields = null)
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
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);

        IBrowserContext context;
        try
        {
            context = await _connection.NewContextAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ScriptBrokenException(ScriptFailure.Timeout, $"The browser did not open a page within {timeout.TotalSeconds:0} seconds.");
        }
        catch (PlaywrightException exception)
        {
            throw new ScriptBrokenException(ScriptFailure.Runtime, $"The browser could not open a page: {exception.Message}", exception);
        }

        IResponse? throttled = null;
        try
        {
            var page = await context.NewPageAsync().ConfigureAwait(false);
            page.SetDefaultTimeout((float)Math.Min(timeout.TotalMilliseconds, 15_000));
            page.Response += (_, response) =>
            {
                if (response.Frame == page.MainFrame && response.Request.IsNavigationRequest)
                {
                    throttled = HostRateLimiter.IsThrottleStatus(response.Status) ? response : null;
                }
            };
            var globals = new ScriptGlobals(page, url.ToString(), deadline.Token);

            var state = await Prepare(script).RunAsync(globals, cancellationToken: deadline.Token)
                .WaitAsync(deadline.Token).ConfigureAwait(false);
            ThrowIfThrottled(throttled);
            return state.ReturnValue;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            ThrowIfThrottled(throttled);
            throw new ScriptBrokenException(ScriptFailure.Timeout, $"The script did not finish within {timeout.TotalSeconds:0} seconds.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not ScriptBrokenException)
        {
            ThrowIfThrottled(throttled);
            throw new ScriptBrokenException(ScriptFailure.Runtime, $"The script failed: {exception.GetType().Name}: {exception.Message}", exception);
        }
        finally
        {
            // A context torn down by a crashed browser or a timed-out script throws on close; that must not replace the real outcome.
            try
            {
                await context.CloseAsync().ConfigureAwait(false);
            }
            catch (PlaywrightException)
            {
            }
        }
    }

    // A 429, 403 or 5xx page holds none of the data, so judging the output would misreport a working script as broken.
    private static void ThrowIfThrottled(IResponse? response)
    {
        if (response is not null)
        {
            throw new ScriptBrokenException(
                ScriptFailure.Throttled,
                $"The site answered {response.Status} for {response.Url}; it is rate limiting or failing, so try again later.");
        }
    }

    /// <summary>Disconnects from the browser. The browser itself keeps running; its session owns it.</summary>
    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    private static Script<string> Prepare(string script)
    {
        if (Compiled.TryGetValue(script, out var cached))
        {
            return cached;
        }

        var compiled = CSharpScript.Create<string>(script, Options, typeof(ScriptGlobals));
        if (compiled.Compile().Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            || ScriptGuard.Check(compiled.GetCompilation()).Count > 0)
        {
            return compiled;
        }

        // Only working, permitted scripts are cached, and the cache is bounded so a long-running host that keeps
        // re-authoring scripts does not hold every old compilation forever.
        if (Compiled.Count >= MaxCachedScripts)
        {
            Compiled.Clear();
        }

        return Compiled.GetOrAdd(script, compiled);
    }
}
