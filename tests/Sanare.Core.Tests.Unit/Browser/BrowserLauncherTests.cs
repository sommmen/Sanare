using Microsoft.Extensions.Time.Testing;
using Sanare.Core.Browser;
using Sanare.Core.Throttling;

namespace Sanare.Core.Tests.Unit.Browser;

[CollectionDefinition(nameof(BrowserLauncherTests), DisableParallelization = true)]
[Collection(nameof(BrowserLauncherTests))]
public class BrowserLauncherTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" Auto ")]
    public void ParseOrder_DefaultsToCloakBrowserThenScraplingThenCamoufox(string? value) =>
        Assert.Equal([BrowserBackend.CloakBrowser, BrowserBackend.Scrapling, BrowserBackend.Camoufox], BrowserLauncher.ParseOrder(value));

    [Fact]
    public void ParseOrder_KeepsTheGivenOrderCaseInsensitivelyAndDropsDuplicates() =>
        Assert.Equal(
            [BrowserBackend.Camoufox, BrowserBackend.External, BrowserBackend.CloakBrowser],
            BrowserLauncher.ParseOrder("Camoufox, external ,cloak,camoufox"));

    [Fact]
    public void ParseOrder_RejectsUnknownNames() =>
        Assert.Throws<InvalidOperationException>(() => BrowserLauncher.ParseOrder("scrapling,firefox"));

    [Fact]
    public async Task LaunchAsync_SkipsUnconfiguredBackendsAndReportsEachOne()
    {
        var license = Environment.GetEnvironmentVariable(BrowserLauncher.CloakBrowserLicenseVariable);
        var endpoint = Environment.GetEnvironmentVariable(ExternalBrowserSession.EndpointVariable);
        Environment.SetEnvironmentVariable(BrowserLauncher.CloakBrowserLicenseVariable, null);
        Environment.SetEnvironmentVariable(ExternalBrowserSession.EndpointVariable, null);
        try
        {
            var failure = await Assert.ThrowsAsync<AggregateException>(() => BrowserLauncher.LaunchAsync(
                [BrowserBackend.CloakBrowser, BrowserBackend.External], cancellationToken: TestContext.Current.CancellationToken));

            Assert.Collection(
                failure.InnerExceptions,
                e => Assert.Contains(BrowserLauncher.CloakBrowserLicenseVariable, e.Message, StringComparison.Ordinal),
                e => Assert.Contains(ExternalBrowserSession.EndpointVariable, e.Message, StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable(BrowserLauncher.CloakBrowserLicenseVariable, license);
            Environment.SetEnvironmentVariable(ExternalBrowserSession.EndpointVariable, endpoint);
        }
    }

    [Fact]
    public async Task LaunchAsync_UsesTheExternalEndpointWhenConfigured()
    {
        var previous = Environment.GetEnvironmentVariable(ExternalBrowserSession.EndpointVariable);
        Environment.SetEnvironmentVariable(ExternalBrowserSession.EndpointVariable, "9260");
        try
        {
            await using var browser = await BrowserLauncher.LaunchAsync(
                [BrowserBackend.External], cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(new Uri("http://127.0.0.1:9260"), browser.Endpoint);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ExternalBrowserSession.EndpointVariable, previous);
        }
    }

    [Fact]
    public async Task LaunchAsync_RetriesTheOrderWhileCloakBrowsersSeatIsTaken()
    {
        var attempts = new List<BrowserBackend>();
        var expected = new StubSession();

        await using var browser = await WithCloakBrowserLicenseAsync(() => BrowserLauncher.LaunchAsync(
            [BrowserBackend.CloakBrowser],
            true,
            null,
            (backend, _, _, _) =>
            {
                attempts.Add(backend);
                return attempts.Count < 3
                    ? Task.FromException<IBrowserSession>(new CloakBrowser.CloakBrowserLicenseError("Session limit reached for this key."))
                    : Task.FromResult<IBrowserSession>(expected);
            },
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(1),
            TestContext.Current.CancellationToken));

        Assert.Same(expected, browser);
        Assert.Equal(3, attempts.Count);
    }

    [Fact]
    public async Task LaunchAsync_HandsTheLimiterToEveryBackendItTriesAcrossSeatRetries()
    {
        var limiter = new HostRateLimiter(new RateLimitOptions { MinDelay = TimeSpan.FromMilliseconds(5) });
        var seen = new List<(BrowserBackend Backend, HostRateLimiter? Limiter)>();
        var expected = new StubSession();

        await using var browser = await WithCloakBrowserLicenseAsync(() => BrowserLauncher.LaunchAsync(
            [BrowserBackend.CloakBrowser, BrowserBackend.Scrapling],
            true,
            limiter,
            (backend, _, passed, _) =>
            {
                seen.Add((backend, passed));
                return seen.Count switch
                {
                    1 => Task.FromException<IBrowserSession>(new CloakBrowser.CloakBrowserLicenseError("Session limit reached for this key.")),
                    2 => Task.FromException<IBrowserSession>(new InvalidOperationException("Chromium is missing.")),
                    _ => Task.FromResult<IBrowserSession>(expected),
                };
            },
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(1),
            TestContext.Current.CancellationToken));

        Assert.Same(expected, browser);
        Assert.Equal([BrowserBackend.CloakBrowser, BrowserBackend.Scrapling, BrowserBackend.CloakBrowser], seen.Select(attempt => attempt.Backend));
        Assert.All(seen, attempt => Assert.Same(limiter, attempt.Limiter));
    }

    [Fact]
    public async Task LaunchAsync_WithALimiterStillSkipsUnconfiguredBackends()
    {
        var license = Environment.GetEnvironmentVariable(BrowserLauncher.CloakBrowserLicenseVariable);
        Environment.SetEnvironmentVariable(BrowserLauncher.CloakBrowserLicenseVariable, null);
        try
        {
            var failure = await Assert.ThrowsAsync<AggregateException>(() => BrowserLauncher.LaunchAsync(
                [BrowserBackend.CloakBrowser], true, new HostRateLimiter(), TestContext.Current.CancellationToken));

            Assert.Contains(BrowserLauncher.CloakBrowserLicenseVariable, Assert.Single(failure.InnerExceptions).Message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(BrowserLauncher.CloakBrowserLicenseVariable, license);
        }
    }

    [Fact]
    public async Task LaunchAsync_GivesUpOnATakenSeatAfterTheTimeout()
    {
        var attempts = 0;
        var time = new FakeTimeProvider();

        var failure = await WithCloakBrowserLicenseAsync(() => Assert.ThrowsAsync<AggregateException>(() => BrowserLauncher.LaunchAsync(
            [BrowserBackend.CloakBrowser],
            true,
            null,
            (_, _, _, _) =>
            {
                attempts++;
                time.Advance(TimeSpan.FromMilliseconds(20));
                return Task.FromException<IBrowserSession>(new CloakBrowser.CloakBrowserLicenseError("Session limit reached for this key."));
            },
            TimeSpan.FromMilliseconds(50),
            TimeSpan.Zero,
            TestContext.Current.CancellationToken,
            time)));

        Assert.Equal(3, attempts);
        Assert.Contains("Session limit", failure.InnerExceptions[^1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LaunchAsync_DoesNotRetryOtherFailures()
    {
        var attempts = 0;

        await WithCloakBrowserLicenseAsync(() => Assert.ThrowsAsync<AggregateException>(() => BrowserLauncher.LaunchAsync(
            [BrowserBackend.CloakBrowser],
            true,
            null,
            (_, _, _, _) =>
            {
                attempts++;
                return Task.FromException<IBrowserSession>(new InvalidOperationException("Chromium is missing."));
            },
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(1),
            TestContext.Current.CancellationToken)));

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task CloakBrowserSession_RetriesALaunchWhileTheSeatIsTaken()
    {
        var attempts = 0;

        var result = await CloakBrowserSession.RetryWhileSeatTakenAsync(
            () => ++attempts < 3
                ? Task.FromException<string>(new CloakBrowser.CloakBrowserLicenseError("Session limit reached for this key."))
                : Task.FromResult("launched"),
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(1),
            TestContext.Current.CancellationToken);

        Assert.Equal("launched", result);
        Assert.Equal(3, attempts);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(200)]
    public async Task CloakBrowserSession_ThrowsTheSeatErrorOnceTheTimeoutIsUsedUp(int timeoutMilliseconds)
    {
        var attempts = 0;

        var failure = await Assert.ThrowsAsync<CloakBrowser.CloakBrowserLicenseError>(() => CloakBrowserSession.RetryWhileSeatTakenAsync(
            () =>
            {
                attempts++;
                return Task.FromException<string>(new CloakBrowser.CloakBrowserLicenseError("Session limit reached for this key."));
            },
            TimeSpan.FromMilliseconds(timeoutMilliseconds),
            TimeSpan.FromMilliseconds(10),
            TestContext.Current.CancellationToken));

        Assert.Contains("Session limit", failure.Message, StringComparison.Ordinal);
        if (timeoutMilliseconds == 0)
        {
            Assert.Equal(1, attempts);
        }
        else
        {
            Assert.InRange(attempts, 2, timeoutMilliseconds);
        }
    }

    [Fact]
    public async Task CloakBrowserSession_DoesNotRetryOtherLicenseErrors()
    {
        var attempts = 0;

        await Assert.ThrowsAsync<CloakBrowser.CloakBrowserLicenseError>(() => CloakBrowserSession.RetryWhileSeatTakenAsync(
            () =>
            {
                attempts++;
                return Task.FromException<string>(new CloakBrowser.CloakBrowserLicenseError("The license key was refused."));
            },
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(1),
            TestContext.Current.CancellationToken));

        Assert.Equal(1, attempts);
    }

    private static async Task<T> WithCloakBrowserLicenseAsync<T>(Func<Task<T>> action)
    {
        var license = Environment.GetEnvironmentVariable(BrowserLauncher.CloakBrowserLicenseVariable);
        Environment.SetEnvironmentVariable(BrowserLauncher.CloakBrowserLicenseVariable, "test-key");
        try
        {
            return await action();
        }
        finally
        {
            Environment.SetEnvironmentVariable(BrowserLauncher.CloakBrowserLicenseVariable, license);
        }
    }

    private sealed class StubSession : IBrowserSession
    {
        public BrowserProtocol Protocol => BrowserProtocol.Cdp;

        public Uri Endpoint => new("http://127.0.0.1:9");

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
