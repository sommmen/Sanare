using System.Text.Json;
using Sanare.Core.Browser;

namespace Sanare.Core.Scripting;

/// <summary>A script's validated output and the browser backend that served the page.</summary>
/// <param name="Data">The output, checked against the schema.</param>
/// <param name="Backend">The backend whose browser the script finally ran in; after an escalation, not the first one tried.</param>
public sealed record ScriptRun(JsonElement Data, BrowserBackend Backend)
{
    /// <summary>Gets the page's DOM when the run ended, when the runner reports it; what a <see cref="FixtureStore"/> keeps.</summary>
    public string? PageHtml { get; init; }
}

/// <summary>Runs extraction scripts and reports which browser backend served each run.</summary>
public interface IScriptRunner : IAsyncDisposable
{
    /// <summary>Runs <paramref name="script"/> against <paramref name="url"/> and returns its output checked against <paramref name="schema"/>.</summary>
    /// <param name="script">The script source.</param>
    /// <param name="url">The page to extract from.</param>
    /// <param name="schema">The JSON Schema the output must match.</param>
    /// <param name="timeout">How long the script may run; <see cref="PlaywrightScriptRunner.DefaultTimeout"/> when omitted.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <exception cref="ScriptBrokenException">The script no longer produces data for the schema, or the site blocked it.</exception>
    Task<ScriptRun> RunScriptAsync(
        string script,
        Uri url,
        JsonElement schema,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);

    /// <summary>Runs <paramref name="script"/> with <paramref name="inputs"/> available to it as <c>Inputs</c> and <c>Files</c>.</summary>
    /// <param name="script">The script source.</param>
    /// <param name="url">The page to extract from.</param>
    /// <param name="schema">The JSON Schema the output must match.</param>
    /// <param name="inputs">The inputs of the run, or <see langword="null"/> for none.</param>
    /// <param name="timeout">How long the script may run; <see cref="PlaywrightScriptRunner.DefaultTimeout"/> when omitted.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <exception cref="ScriptInputException"><paramref name="inputs"/> are invalid, for example a file over <see cref="ScriptInputs.MaxFileBytes"/>.</exception>
    /// <exception cref="ScriptBrokenException">The script no longer produces data for the schema, or the site blocked it.</exception>
    /// <exception cref="NotSupportedException">The runner does not pass inputs and <paramref name="inputs"/> are not empty.</exception>
    Task<ScriptRun> RunScriptAsync(
        string script,
        Uri url,
        JsonElement schema,
        ScriptInputs? inputs,
        TimeSpan? timeout,
        CancellationToken cancellationToken) =>
        inputs is null || inputs.IsEmpty
            ? RunScriptAsync(script, url, schema, timeout, cancellationToken)
            : throw new NotSupportedException($"{GetType().Name} does not pass script inputs.");

    /// <summary>Runs <paramref name="script"/> against a recorded page with no network; see <see cref="PlaywrightScriptRunner.RunOnFixtureAsync"/>.</summary>
    /// <param name="script">The script source.</param>
    /// <param name="fixture">The recorded page.</param>
    /// <param name="schema">The JSON Schema the output must match.</param>
    /// <param name="inputs">The inputs of the run, or <see langword="null"/> for none.</param>
    /// <param name="timeout">How long the script may run.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <exception cref="NotSupportedException">The runner cannot replay a fixture.</exception>
    Task<FixtureRun> RunOnFixtureAsync(
        string script,
        FixtureReplay fixture,
        JsonElement schema,
        ScriptInputs? inputs,
        TimeSpan? timeout,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException($"{GetType().Name} cannot run a script on a fixture.");
}
