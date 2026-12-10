using Microsoft.Extensions.Time.Testing;
using Sanare.Core.Throttling;

namespace Sanare.Core.Tests.Unit.Throttling;

public class HostRateLimiterTests
{
    private static readonly Uri Shop = new("https://shop.example/products/1");
    private static readonly Uri ShopOtherPage = new("https://shop.example/products/2");
    private static readonly Uri Blog = new("https://blog.example/");

    private static readonly RateLimitOptions Options = new()
    {
        MinDelay = TimeSpan.FromSeconds(2),
        Jitter = TimeSpan.FromSeconds(1),
        BackoffBase = TimeSpan.FromSeconds(5),
        MaxBackoff = TimeSpan.FromSeconds(60),
    };

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public void TryReserve_SpacesRequestsToOneHostByMinDelayPlusJitter()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0.5));

        Assert.True(limiter.TryReserve(Shop, TimeSpan.MaxValue, out var first));
        Assert.True(limiter.TryReserve(ShopOtherPage, TimeSpan.MaxValue, out var second));
        Assert.True(limiter.TryReserve(Shop, TimeSpan.MaxValue, out var third));

        Assert.Equal(TimeSpan.Zero, first);
        Assert.Equal(TimeSpan.FromSeconds(2.5), second);
        Assert.Equal(TimeSpan.FromSeconds(5), third);
    }

    [Fact]
    public void TryReserve_JitterVariesTheSpacing()
    {
        var low = new HostRateLimiter(Options, _time, new FixedRandom(0));
        var high = new HostRateLimiter(Options, _time, new FixedRandom(0.99));

        low.TryReserve(Shop, TimeSpan.MaxValue, out _);
        high.TryReserve(Shop, TimeSpan.MaxValue, out _);
        low.TryReserve(Shop, TimeSpan.MaxValue, out var lowWait);
        high.TryReserve(Shop, TimeSpan.MaxValue, out var highWait);

        Assert.Equal(TimeSpan.FromSeconds(2), lowWait);
        Assert.Equal(TimeSpan.FromSeconds(2.99), highWait);
    }

    [Fact]
    public void TryReserve_DoesNotPaceDifferentHostsAgainstEachOther()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0.5));

        limiter.TryReserve(Shop, TimeSpan.MaxValue, out _);
        limiter.TryReserve(Blog, TimeSpan.MaxValue, out var blogWait);

        Assert.Equal(TimeSpan.Zero, blogWait);
    }

    [Fact]
    public void TryReserve_AllowsTheNextRequestOnceTheDelayHasPassed()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0.5));

        limiter.TryReserve(Shop, TimeSpan.MaxValue, out _);
        _time.Advance(TimeSpan.FromSeconds(10));
        limiter.TryReserve(Shop, TimeSpan.MaxValue, out var wait);

        Assert.Equal(TimeSpan.Zero, wait);
    }

    [Fact]
    public void TryReserve_ClaimsNothingWhenTheTurnIsBeyondMaxWait()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));
        limiter.RecordResponse(Shop, 429);

        Assert.False(limiter.TryReserve(Shop, TimeSpan.FromSeconds(1), out var wait));
        Assert.Equal(TimeSpan.FromSeconds(5), wait);
        Assert.Equal(TimeSpan.FromSeconds(5), limiter.Cooldown(Shop));
    }

    [Theory]
    [InlineData(429)]
    [InlineData(403)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(599)]
    public void RecordResponse_PausesTheHostOnThrottleStatuses(int status)
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));

        var pause = limiter.RecordResponse(Shop, status);

        Assert.Equal(TimeSpan.FromSeconds(5), pause);
        Assert.Equal(TimeSpan.FromSeconds(5), limiter.Cooldown(ShopOtherPage));
        Assert.Equal(TimeSpan.Zero, limiter.Cooldown(Blog));
    }

    [Theory]
    [InlineData(200)]
    [InlineData(301)]
    [InlineData(404)]
    [InlineData(401)]
    public void RecordResponse_IgnoresOtherStatuses(int status)
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));

        Assert.Null(limiter.RecordResponse(Shop, status));
        Assert.Equal(TimeSpan.Zero, limiter.Cooldown(Shop));
    }

    [Fact]
    public void RecordResponse_DoublesTheBackoffPerConsecutiveFailureUpToTheCap()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));

        var pauses = Enumerable.Range(0, 6).Select(_ => limiter.RecordResponse(Shop, 503)!.Value.TotalSeconds).ToArray();

        Assert.Equal([5, 10, 20, 40, 60, 60], pauses);
    }

    [Fact]
    public void RecordResponse_AddsJitterToTheBackoff()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0.5));

        Assert.Equal(TimeSpan.FromSeconds(5.5), limiter.RecordResponse(Shop, 429));
    }

    [Fact]
    public void RecordResponse_ASuccessResetsTheBackoff()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));
        limiter.RecordResponse(Shop, 429);
        limiter.RecordResponse(Shop, 429);

        limiter.RecordResponse(Shop, 200);

        Assert.Equal(TimeSpan.FromSeconds(5), limiter.RecordResponse(Shop, 429));
    }

    [Fact]
    public void RecordResponse_HonoursALongerRetryAfterInSeconds()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));

        Assert.Equal(TimeSpan.FromSeconds(30), limiter.RecordResponse(Shop, 429, "30"));
        Assert.Equal(TimeSpan.FromSeconds(30), limiter.Cooldown(Shop));
    }

    [Fact]
    public void RecordResponse_HonoursRetryAfterAsAnHttpDate()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));
        var date = _time.GetUtcNow().AddSeconds(45).ToString("r");

        Assert.Equal(TimeSpan.FromSeconds(45), limiter.RecordResponse(Shop, 503, date));
    }

    [Fact]
    public void RecordResponse_KeepsTheExponentialBackoffWhenRetryAfterIsShorter()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));

        Assert.Equal(TimeSpan.FromSeconds(5), limiter.RecordResponse(Shop, 429, "1"));
    }

    [Fact]
    public void RecordResponse_CapsRetryAfterAtMaxBackoff()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));

        Assert.Equal(TimeSpan.FromSeconds(60), limiter.RecordResponse(Shop, 429, "86400"));
    }

    [Fact]
    public void GetStatistics_CountsClaimedTurnsPerHostAndNotRefusedOnes()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));

        limiter.TryReserve(Shop, TimeSpan.MaxValue, out _);
        limiter.TryReserve(ShopOtherPage, TimeSpan.MaxValue, out _);
        limiter.TryReserve(Blog, TimeSpan.MaxValue, out _);
        limiter.RecordResponse(Blog, 429, "30");
        limiter.TryReserveUnlessPaused(Blog, TimeSpan.FromSeconds(1), out _);

        Assert.Equal(2, limiter.GetStatistics(Shop).Requests);
        Assert.Equal(1, limiter.GetStatistics(Blog).Requests);
        Assert.Equal(0, limiter.GetStatistics(new Uri("https://other.example/")).Requests);
        Assert.Equal(3, limiter.GetTotalStatistics().Requests);
    }

    [Fact]
    public async Task GetStatistics_DoesNotCountATurnThatWasGivenBack()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));
        await limiter.WaitTurnAsync(Shop, TestContext.Current.CancellationToken);
        using var cts = new CancellationTokenSource();

        var waiting = limiter.WaitTurnAsync(Shop, cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        Assert.Equal(1, limiter.GetStatistics(Shop).Requests);
    }

    [Fact]
    public void GetStatistics_CountsThrottleResponsesByStatusAndThePausesTheyApplied()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));

        limiter.RecordResponse(Shop, 429);
        limiter.RecordResponse(ShopOtherPage, 429);
        limiter.RecordResponse(Shop, 503);
        limiter.RecordResponse(Shop, 200);
        limiter.RecordResponse(Blog, 403);

        var shop = limiter.GetStatistics(Shop);
        Assert.Equal(2, shop.ThrottleResponses[429]);
        Assert.Equal(1, shop.ThrottleResponses[503]);
        Assert.DoesNotContain(200, shop.ThrottleResponses.Keys);
        Assert.Equal(3, shop.Blocks);
        Assert.Equal(3, shop.Pauses);
        Assert.Equal(0, shop.Challenges);
        var total = limiter.GetTotalStatistics();
        Assert.Equal(4, total.Blocks);
        Assert.Equal(1, total.ThrottleResponses[403]);
        Assert.Equal(["blog.example", "shop.example"], limiter.GetAllStatistics().Keys.Order());
    }

    [Fact]
    public void GetStatistics_DoesNotCountAPauseThatDidNotExtendTheCurrentOne()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));
        limiter.RecordResponse(Shop, 429, "30");

        limiter.RecordResponse(Shop, 429);

        var shop = limiter.GetStatistics(Shop);
        Assert.Equal(2, shop.ThrottleResponses[429]);
        Assert.Equal(1, shop.Pauses);
    }

    [Fact]
    public void RecordRetry_CountsRetriesPerHost()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));

        limiter.RecordRetry(Shop);
        limiter.RecordRetry(ShopOtherPage);

        Assert.Equal(2, limiter.GetStatistics(Shop).Retries);
        Assert.Equal(0, limiter.GetStatistics(Blog).Retries);
    }

    [Fact]
    public void RecordChallenge_PausesTheHostLikeAThrottleStatusAndCountsAChallenge()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));

        var pause = limiter.RecordChallenge(Shop);

        Assert.Equal(TimeSpan.FromSeconds(5), pause);
        Assert.Equal(TimeSpan.FromSeconds(5), limiter.Cooldown(ShopOtherPage));
        var shop = limiter.GetStatistics(Shop);
        Assert.Equal(1, shop.Challenges);
        Assert.Equal(1, shop.Pauses);
        Assert.Equal(1, shop.Blocks);
        Assert.Empty(shop.ThrottleResponses);
    }

    [Fact]
    public void RecordChallenge_ADoublingBackoffSurvivesTheChallengePageBeingServedAs200()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));
        limiter.RecordResponse(Shop, 429);
        limiter.RecordResponse(Shop, 200);

        var first = limiter.RecordChallenge(Shop);
        limiter.RecordResponse(Shop, 200);
        var second = limiter.RecordChallenge(Shop);

        Assert.Equal(TimeSpan.FromSeconds(10), first);
        Assert.Equal(TimeSpan.FromSeconds(20), second);
    }

    [Fact]
    public void RecordChallenge_KeepsDoublingWhenOtherResponsesFromTheHostArrivedBeforeIt()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));
        limiter.RecordResponse(Shop, 429);
        limiter.RecordResponse(Shop, 429);
        limiter.RecordResponse(Shop, 200);
        limiter.RecordResponse(ShopOtherPage, 302);
        limiter.RecordResponse(Shop, 200);

        Assert.Equal(TimeSpan.FromSeconds(20), limiter.RecordChallenge(Shop));
    }

    [Fact]
    public void RecordResponse_AGenuineSuccessStillResetsTheBackoffWhenNoChallengeFollows()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));
        limiter.RecordResponse(Shop, 429);
        limiter.RecordResponse(Shop, 200);

        Assert.Equal(TimeSpan.FromSeconds(5), limiter.RecordResponse(Shop, 429));
    }
    [Fact]
    public void Cooldown_IgnoresTheQueueOfOrdinaryRequests()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0.5));

        for (var i = 0; i < 10; i++)
        {
            Assert.True(limiter.TryReserve(Shop, TimeSpan.MaxValue, out _));
        }

        Assert.Equal(TimeSpan.Zero, limiter.Cooldown(Shop));
    }

    [Fact]
    public void TryReserveUnlessPaused_QueuesBehindPacingButRefusesALongBackoff()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));
        for (var i = 0; i < 10; i++)
        {
            limiter.TryReserve(Shop, TimeSpan.MaxValue, out _);
        }

        Assert.True(limiter.TryReserveUnlessPaused(Shop, TimeSpan.FromSeconds(1), out var queued));
        Assert.Equal(TimeSpan.FromSeconds(20), queued);

        limiter.RecordResponse(Blog, 429, "30");
        Assert.False(limiter.TryReserveUnlessPaused(Blog, TimeSpan.FromSeconds(10), out var refused));
        Assert.Equal(TimeSpan.FromSeconds(30), refused);
        Assert.Equal(TimeSpan.FromSeconds(30), limiter.Cooldown(Blog));
    }

    [Fact]
    public void TryReserve_StartsAfterTheBackoffThenResumesPacing()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));
        limiter.RecordResponse(Shop, 429);

        limiter.TryReserve(Shop, TimeSpan.MaxValue, out var first);
        limiter.TryReserve(Shop, TimeSpan.MaxValue, out var second);

        Assert.Equal(TimeSpan.FromSeconds(5), first);
        Assert.Equal(TimeSpan.FromSeconds(7), second);
        Assert.Equal(TimeSpan.FromSeconds(5), limiter.Cooldown(Shop));
    }

    [Theory]
    [InlineData("99999999999")]
    [InlineData("2147483648")]
    [InlineData("99999999999999999999999999999999")]
    public void RecordResponse_CapsAnOutOfRangeRetryAfterAtMaxBackoff(string retryAfter)
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));

        Assert.Equal(TimeSpan.FromSeconds(60), limiter.RecordResponse(Shop, 429, retryAfter));
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("-5")]
    public void RecordResponse_IgnoresANonNumericRetryAfter(string retryAfter)
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));

        Assert.Equal(TimeSpan.FromSeconds(5), limiter.RecordResponse(Shop, 429, retryAfter));
    }

    [Fact]
    public async Task WaitTurnAsync_AlreadyCancelledDoesNotConsumeTheTurn()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));
        await limiter.WaitTurnAsync(Shop, TestContext.Current.CancellationToken);
        using var cancelled = new CancellationTokenSource(0);

        for (var i = 0; i < 5; i++)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => limiter.WaitTurnAsync(Shop, cancelled.Token));
        }

        limiter.TryReserve(Shop, TimeSpan.MaxValue, out var wait);
        Assert.Equal(TimeSpan.FromSeconds(2), wait);
    }

    [Fact]
    public async Task WaitTurnAsync_CancelledWhileWaitingGivesTheTurnBack()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));
        await limiter.WaitTurnAsync(Shop, TestContext.Current.CancellationToken);
        using var cts = new CancellationTokenSource();

        var waiting = limiter.WaitTurnAsync(Shop, cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        limiter.TryReserve(Shop, TimeSpan.MaxValue, out var wait);
        Assert.Equal(TimeSpan.FromSeconds(2), wait);
    }

    [Fact]
    public async Task WaitTurnAsync_CancelledBehindALaterWaiterKeepsTheLaterWaitersTurn()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));
        await limiter.WaitTurnAsync(Shop, TestContext.Current.CancellationToken);
        using var cts = new CancellationTokenSource();

        var cancelled = limiter.WaitTurnAsync(Shop, cts.Token);
        var later = limiter.WaitTurnAsync(Shop, TestContext.Current.CancellationToken);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        _time.Advance(TimeSpan.FromSeconds(4));

        await later.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task WaitTurnAsync_CompletesOnlyAfterTheHostsTurn()
    {
        var limiter = new HostRateLimiter(Options, _time, new FixedRandom(0));
        await limiter.WaitTurnAsync(Shop, TestContext.Current.CancellationToken);

        var second = limiter.WaitTurnAsync(Shop, TestContext.Current.CancellationToken);
        _time.Advance(TimeSpan.FromSeconds(1.9));
        Assert.False(second.IsCompleted);
        _time.Advance(TimeSpan.FromSeconds(0.1));

        await second.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public void HostKey_SeparatesPortsButIgnoresSchemeDefaultPortAndCase()
    {
        Assert.Equal("shop.example", HostRateLimiter.HostKey(new Uri("https://SHOP.example/a")));
        Assert.Equal("shop.example", HostRateLimiter.HostKey(new Uri("http://shop.example/b")));
        Assert.Equal("127.0.0.1:8080", HostRateLimiter.HostKey(new Uri("http://127.0.0.1:8080/")));
    }

    [Fact]
    public void Constructor_RejectsInvalidOptions()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new HostRateLimiter(Options with { MinDelay = TimeSpan.FromSeconds(-1) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HostRateLimiter(Options with { MaxBackoff = TimeSpan.FromSeconds(1) }));
    }

    [Fact]
    public void RecordEscalation_CountsTheEscalationAndTakesBackThePauseTheChallengeApplied()
    {
        var limiter = new HostRateLimiter(Options with { Jitter = TimeSpan.Zero }, _time);
        limiter.RecordChallenge(Shop);
        Assert.Equal(TimeSpan.FromSeconds(5), limiter.Cooldown(Shop));

        limiter.RecordEscalation(Shop);

        var statistics = limiter.GetStatistics(Shop);
        Assert.Equal(TimeSpan.Zero, limiter.Cooldown(Shop));
        Assert.Equal(1, statistics.Escalations);
        Assert.Equal(1, statistics.Challenges);
        Assert.Equal(1, statistics.Pauses);
        Assert.Equal(1, limiter.GetTotalStatistics().Escalations);
    }

    [Fact]
    public void RecordEscalation_TakesBackTheBackoffStepSoTheNextChallengeStartsOverAtTheBase()
    {
        var limiter = new HostRateLimiter(Options with { Jitter = TimeSpan.Zero }, _time);
        limiter.RecordChallenge(Shop);
        limiter.RecordEscalation(Shop);

        Assert.Equal(TimeSpan.FromSeconds(5), limiter.RecordChallenge(Shop));
    }

    [Fact]
    public void RecordEscalation_KeepsAPauseThatWasAlreadyRunning()
    {
        var limiter = new HostRateLimiter(Options with { Jitter = TimeSpan.Zero }, _time);
        limiter.RecordResponse(Shop, 429, "30");
        limiter.RecordChallenge(Shop);

        limiter.RecordEscalation(Shop);

        Assert.Equal(TimeSpan.FromSeconds(30), limiter.Cooldown(Shop));
    }

    [Fact]
    public void RecordEscalation_LeavesAPauseRecordedAfterTheChallengeAlone()
    {
        var limiter = new HostRateLimiter(Options with { Jitter = TimeSpan.Zero }, _time);
        limiter.RecordChallenge(Shop);
        limiter.RecordResponse(Shop, 429, "30");

        limiter.RecordEscalation(Shop);

        Assert.Equal(TimeSpan.FromSeconds(30), limiter.Cooldown(Shop));
    }

    [Fact]
    public void RecordEscalation_OnlyAffectsTheChallengedHost()
    {
        var limiter = new HostRateLimiter(Options with { Jitter = TimeSpan.Zero }, _time);
        limiter.RecordChallenge(Blog);
        limiter.RecordChallenge(Shop);

        limiter.RecordEscalation(Shop);

        Assert.Equal(TimeSpan.FromSeconds(5), limiter.Cooldown(Blog));
        Assert.Equal(0, limiter.GetStatistics(Blog).Escalations);
    }
    private sealed class FixedRandom(double value) : Random
    {
        public override double NextDouble() => value;
    }
}
