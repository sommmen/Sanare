using System.Text.Json;
using Sanare.Core.Browser;
using Sanare.Core.Scripting;
using Sanare.Core.Throttling;

namespace Sanare.Sample;

/// <summary>Runs each script on the pool's first backend that starts and never escalates, as a pinned <c>--browser</c> does without a pool.</summary>
internal sealed class PinnedPoolRunner(BrowserPool pool, IChallengeDetector? challengeDetector) : IScriptRunner
{
    public Task<ScriptRun> RunScriptAsync(string script, Uri url, JsonElement schema, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        RunScriptAsync(script, url, schema, null, timeout, cancellationToken);

    public async Task<ScriptRun> RunScriptAsync(string script, Uri url, JsonElement schema, ScriptInputs? inputs, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        await using var lease = await pool.LeaseAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await new PlaywrightScriptRunner(lease.Session, challengeDetector, pool.RateLimiter)
                .RunScriptAsync(script, url, schema, inputs, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (ScriptBrokenException exception) when (exception.Failure is ScriptFailure.Runtime or ScriptFailure.Timeout && exception.Message.StartsWith("The browser ", StringComparison.Ordinal))
        {
            lease.Discard();
            throw;
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
