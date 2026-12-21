using System.Text.Json;
using Sanare.Core.Browser;
using Sanare.Core.Throttling;

namespace Sanare.Core.Scripting;

// Leases the backend's pooled browser for one run; disposing it leaves the pool and its browsers to the pool's owner.
internal sealed class PooledScriptRunner(BrowserPool pool, BrowserBackend backend, IChallengeDetector? challengeDetector) : IScriptRunner
{
    public Task<ScriptRun> RunScriptAsync(string script, Uri url, JsonElement schema, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        RunScriptAsync(script, url, schema, null, timeout, cancellationToken);

    public async Task<ScriptRun> RunScriptAsync(string script, Uri url, JsonElement schema, ScriptInputs? inputs, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        BrowserLease lease;
        try
        {
            lease = await pool.LeaseAsync(backend, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or ObjectDisposedException))
        {
            throw new BackendUnavailableException(exception);
        }

        try
        {
            return await new PlaywrightScriptRunner(lease.Session, challengeDetector, pool.RateLimiter)
                .RunScriptAsync(script, url, schema, inputs, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (ScriptBrokenException exception) when (BrowserUnavailable(exception))
        {
            lease.Discard();
            throw;
        }
        finally
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task<FixtureRun> RunOnFixtureAsync(string script, FixtureReplay fixture, JsonElement schema, ScriptInputs? inputs, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        BrowserLease lease;
        try
        {
            lease = await pool.LeaseAsync(backend, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or ObjectDisposedException))
        {
            throw new BackendUnavailableException(exception);
        }

        try
        {
            return await new PlaywrightScriptRunner(lease.Session, challengeDetector, pool.RateLimiter)
                .RunOnFixtureAsync(script, fixture, schema, inputs, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (ScriptBrokenException exception) when (BrowserUnavailable(exception))
        {
            lease.Discard();
            throw;
        }
        finally
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // Lets the escalating runner skip a backend whose browser cannot be started, as it does for a runner that cannot be created.
    internal sealed class BackendUnavailableException(Exception inner) : Exception(inner.Message, inner);

    // A dead browser fails every later run on it, so the pool must start a new one.
    internal static bool BrowserUnavailable(ScriptBrokenException exception) =>
        exception.Failure is ScriptFailure.Runtime or ScriptFailure.Timeout
        && exception.Message.StartsWith("The browser ", StringComparison.Ordinal);
}
