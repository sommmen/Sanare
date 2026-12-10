using System.Text.Json;
using Sanare.Core.Browser;

namespace Sanare.Core.Scripting;

/// <summary>A script's validated output and the browser backend that served the page.</summary>
/// <param name="Data">The output, checked against the schema.</param>
/// <param name="Backend">The backend whose browser the script finally ran in; after an escalation, not the first one tried.</param>
public sealed record ScriptRun(JsonElement Data, BrowserBackend Backend);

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
}
