using System.Text.Json;
using Sanare.Core.Browser;
using Sanare.Core.Extraction;
using Sanare.Core.Scripting;
using Sanare.Core.Throttling;

namespace Sanare.Core.Tests.Unit.Browser;

[Collection(nameof(BrowserLauncherTests))]
public class LightpandaLauncherTests
{
    private static readonly Uri Page = new("https://shop.example/products/1");

    private static readonly JsonElement Schema = SchemaJson.Parse("""{"type":"object"}""");

    private static readonly JsonElement Data = SchemaJson.Parse("""{"name":"Widget"}""");

    [Fact]
    public void ParseOrder_AcceptsLightpandaAndLeavesItOutOfTheDefaultOrder()
    {
        Assert.Equal(
            [BrowserBackend.Lightpanda, BrowserBackend.CloakBrowser, BrowserBackend.Scrapling, BrowserBackend.Camoufox],
            BrowserLauncher.ParseOrder("Lightpanda,cloakbrowser,scrapling,camoufox"));
        Assert.DoesNotContain(BrowserBackend.Lightpanda, BrowserLauncher.DefaultOrder);
        Assert.DoesNotContain(BrowserBackend.Lightpanda, BrowserLauncher.ParseOrder("auto"));
    }

    [Fact]
    public async Task LaunchAsync_FallsPastALightpandaThatCannotStartToTheNextBackend()
    {
        var attempts = new List<BrowserBackend>();
        var previous = Environment.GetEnvironmentVariable(LightpandaBrowserSession.ExecutablePathVariable);
        Environment.SetEnvironmentVariable(LightpandaBrowserSession.ExecutablePathVariable, "lightpanda");
        try
        {
            var session = await BrowserLauncher.LaunchAsync(
                [BrowserBackend.Lightpanda, BrowserBackend.Camoufox],
                headless: true,
                rateLimiter: null,
                (backend, _, _, _) =>
                {
                    attempts.Add(backend);
                    return backend == BrowserBackend.Lightpanda
                        ? Task.FromException<IBrowserSession>(new InvalidOperationException("no binary"))
                        : Task.FromResult<IBrowserSession>(new ExternalBrowserSession(new Uri("http://127.0.0.1:9222")));
                },
                TimeSpan.Zero,
                TimeSpan.Zero,
                TestContext.Current.CancellationToken);

            Assert.Equal([BrowserBackend.Lightpanda, BrowserBackend.Camoufox], attempts);
            Assert.IsType<ExternalBrowserSession>(session);
        }
        finally
        {
            Environment.SetEnvironmentVariable(LightpandaBrowserSession.ExecutablePathVariable, previous);
        }
    }

    [Fact]
    public async Task LaunchAsync_ReportsAMissingConfiguredBinaryByItsVariable()
    {
        var previous = Environment.GetEnvironmentVariable(LightpandaBrowserSession.ExecutablePathVariable);
        Environment.SetEnvironmentVariable(LightpandaBrowserSession.ExecutablePathVariable, Path.Combine(Path.GetTempPath(), $"sanare-missing-{Guid.NewGuid():N}"));
        try
        {
            var failure = await Assert.ThrowsAsync<AggregateException>(() =>
                BrowserLauncher.LaunchAsync([BrowserBackend.Lightpanda], cancellationToken: TestContext.Current.CancellationToken));

            Assert.Contains(LightpandaBrowserSession.ExecutablePathVariable, failure.InnerExceptions.Single().Message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(LightpandaBrowserSession.ExecutablePathVariable, previous);
        }
    }

    [Fact]
    public async Task LaunchAsync_SkipsLightpandaOnWindowsWithoutAWrapperAndSaysWhy()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Lightpanda has no Windows build.");
        var previous = Environment.GetEnvironmentVariable(LightpandaBrowserSession.ExecutablePathVariable);
        Environment.SetEnvironmentVariable(LightpandaBrowserSession.ExecutablePathVariable, null);
        try
        {
            var failure = await Assert.ThrowsAsync<AggregateException>(() =>
                BrowserLauncher.LaunchAsync([BrowserBackend.Lightpanda], cancellationToken: TestContext.Current.CancellationToken));

            var message = failure.InnerExceptions.Single().Message;
            Assert.Contains("Lightpanda skipped", message, StringComparison.Ordinal);
            Assert.Contains(LightpandaBrowserSession.ExecutablePathVariable, message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(LightpandaBrowserSession.ExecutablePathVariable, previous);
        }
    }

    [Fact]
    public async Task Pool_NeverCachesLightpandaSoEveryLeaseStartsItsOwnProcess()
    {
        var launched = new List<FakeLightpanda>();
        await using var pool = new BrowserPool(
            new BrowserPoolOptions { Order = [BrowserBackend.Lightpanda] },
            (_, _, _) =>
            {
                var session = new FakeLightpanda();
                launched.Add(session);
                return Task.FromResult<IBrowserSession>(session);
            },
            _ => true,
            TimeProvider.System,
            _ => BrowserBackend.Lightpanda);

        await using (var first = await pool.LeaseAsync(BrowserBackend.Lightpanda, TestContext.Current.CancellationToken))
        {
            Assert.False(first.Reused);
        }

        await using (var second = await pool.LeaseAsync(BrowserBackend.Lightpanda, TestContext.Current.CancellationToken))
        {
            Assert.False(second.Reused);
        }

        Assert.Equal(2, launched.Count);
        Assert.True(launched[0].Disposed);
    }

    [Theory]
    [InlineData(ScriptFailure.Runtime)]
    [InlineData(ScriptFailure.Timeout)]
    [InlineData(ScriptFailure.InvalidOutput)]
    [InlineData(ScriptFailure.NoData)]
    [InlineData(ScriptFailure.RequiredFieldEmpty)]
    public async Task Escalation_RetriesAScriptFailureOnLightpandaOnTheNextBackend(ScriptFailure failure)
    {
        var lightpanda = new FakeRunner(BrowserBackend.Lightpanda, () => throw new ScriptBrokenException(failure, "the page needs rendering"));
        var camoufox = new FakeRunner(BrowserBackend.Camoufox, () => new ScriptRun(Data, BrowserBackend.Camoufox));
        await using var runner = Runner([BrowserBackend.Lightpanda, BrowserBackend.Camoufox], lightpanda, camoufox);

        var run = await runner.RunScriptAsync("return \"{}\";", Page, Schema, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(BrowserBackend.Camoufox, run.Backend);
        Assert.Equal(1, lightpanda.Attempts);
        Assert.Equal(1, camoufox.Attempts);
    }

    [Theory]
    [InlineData(ScriptFailure.Compilation)]
    [InlineData(ScriptFailure.Throttled)]
    public async Task Escalation_DoesNotRetryAFailureAnotherBrowserWouldMeetToo(ScriptFailure failure)
    {
        var lightpanda = new FakeRunner(BrowserBackend.Lightpanda, () => throw new ScriptBrokenException(failure, "same everywhere"));
        var camoufox = new FakeRunner(BrowserBackend.Camoufox, () => new ScriptRun(Data, BrowserBackend.Camoufox));
        await using var runner = Runner([BrowserBackend.Lightpanda, BrowserBackend.Camoufox], lightpanda, camoufox);

        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(() =>
            runner.RunScriptAsync("return \"{}\";", Page, Schema, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(failure, broken.Failure);
        Assert.Equal(0, camoufox.Attempts);
    }

    [Fact]
    public async Task Escalation_EscalatesAChallengeOnLightpandaLikeOnAnyBackend()
    {
        var lightpanda = new FakeRunner(BrowserBackend.Lightpanda, () => throw new ScriptBrokenException(ScriptFailure.Throttled, "challenge", challengeUrl: Page));
        var camoufox = new FakeRunner(BrowserBackend.Camoufox, () => new ScriptRun(Data, BrowserBackend.Camoufox));
        await using var runner = Runner([BrowserBackend.Lightpanda, BrowserBackend.Camoufox], lightpanda, camoufox);

        var run = await runner.RunScriptAsync("return \"{}\";", Page, Schema, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(BrowserBackend.Camoufox, run.Backend);
    }

    [Fact]
    public async Task Escalation_EndsWithTheLightpandaFailureWhenNoLaterBackendCanRun()
    {
        var lightpanda = new FakeRunner(BrowserBackend.Lightpanda, () => throw new ScriptBrokenException(ScriptFailure.NoData, "empty page"));
        await using var runner = Runner([BrowserBackend.Lightpanda, BrowserBackend.Camoufox], lightpanda);

        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(() =>
            runner.RunScriptAsync("return \"{}\";", Page, Schema, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(ScriptFailure.NoData, broken.Failure);
    }

    [Fact]
    public async Task Escalation_KeepsAScriptFailureOnTheLastBackendAsIs()
    {
        var lightpanda = new FakeRunner(BrowserBackend.Lightpanda, () => throw new ScriptBrokenException(ScriptFailure.Runtime, "boom"));
        await using var runner = Runner([BrowserBackend.Lightpanda], lightpanda);

        var broken = await Assert.ThrowsAsync<ScriptBrokenException>(() =>
            runner.RunScriptAsync("return \"{}\";", Page, Schema, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(ScriptFailure.Runtime, broken.Failure);
    }

    [Fact]
    public async Task Escalation_DoesNotRetryAScriptFailureOnABackendOtherThanLightpanda()
    {
        var cloak = new FakeRunner(BrowserBackend.CloakBrowser, () => throw new ScriptBrokenException(ScriptFailure.Runtime, "selector gone"));
        var camoufox = new FakeRunner(BrowserBackend.Camoufox, () => new ScriptRun(Data, BrowserBackend.Camoufox));
        await using var runner = Runner([BrowserBackend.CloakBrowser, BrowserBackend.Camoufox], cloak, camoufox);

        await Assert.ThrowsAsync<ScriptBrokenException>(() =>
            runner.RunScriptAsync("return \"{}\";", Page, Schema, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(0, camoufox.Attempts);
    }

    private static EscalatingScriptRunner Runner(BrowserBackend[] order, params FakeRunner[] runners) =>
        new(
            order,
            (backend, _) => Task.FromResult<IScriptRunner>(runners.SingleOrDefault(runner => runner.Backend == backend)
                ?? throw new InvalidOperationException($"{backend} is not installed.")),
            new HostRateLimiter());

    private sealed class FakeRunner(BrowserBackend backend, Func<ScriptRun> behaviour) : IScriptRunner
    {
        public BrowserBackend Backend { get; } = backend;

        public int Attempts { get; private set; }

        public Task<ScriptRun> RunScriptAsync(string script, Uri url, JsonElement schema, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            Attempts++;
            try
            {
                return Task.FromResult(behaviour());
            }
            catch (ScriptBrokenException exception)
            {
                return Task.FromException<ScriptRun>(exception);
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeLightpanda : IBrowserSession
    {
        public bool Disposed { get; private set; }

        public BrowserProtocol Protocol => BrowserProtocol.Cdp;

        public Uri Endpoint => new("http://127.0.0.1:9222");

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
