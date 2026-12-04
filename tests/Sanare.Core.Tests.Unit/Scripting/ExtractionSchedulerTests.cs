using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Sanare.Core.Scripting;

namespace Sanare.Core.Tests.Unit.Scripting;

public class ExtractionSchedulerTests
{
    private static readonly Uri[] Pages = [new("https://shop.example/a"), new("https://shop.example/b")];

    private static readonly JsonElement Schema = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone();

    private static readonly StoredScript Script = new("script.csx", "return \"{}\";", DateTimeOffset.UnixEpoch, [], "abc", [], null);

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture));

    private static IReadOnlyList<BatchExtractionResult> Results(IReadOnlyList<Uri> urls, Func<Uri, bool> succeeds) =>
        [.. urls.Select(url => succeeds(url)
            ? new BatchExtractionResult(url, new ScriptedExtraction<JsonElement>(Schema, ExtractionSource.StoredScript, Script), null)
            : new BatchExtractionResult(url, null, new ScriptBrokenException(ScriptFailure.NoData, "empty")))];

    private ExtractionScheduler Scheduler(
        Func<IReadOnlyList<Uri>, CancellationToken, Task<IReadOnlyList<BatchExtractionResult>>>? extract = null) =>
        new((urls, _, _, token) => (extract ?? ((u, _) => Task.FromResult(Results(u, _ => true))))(urls, token), _time);

    [Fact]
    public async Task RunAsync_ExtractsNowThenOnceEveryIntervalAndStopsAtMaxRuns()
    {
        var starts = new List<DateTimeOffset>();
        var scheduler = Scheduler((urls, _) =>
        {
            starts.Add(_time.GetUtcNow());
            return Task.FromResult(Results(urls, _ => true));
        });
        var interval = TimeSpan.FromMinutes(10);
        var ct = TestContext.Current.CancellationToken;

        var runs = new List<ExtractionRun>();
        var consumer = Task.Run(
            async () =>
            {
                await foreach (var run in scheduler.RunAsync(Pages, Schema, interval, maxRuns: 3, cancellationToken: ct))
                {
                    runs.Add(run);
                }
            },
            ct);

        while (!consumer.IsCompleted)
        {
            await Task.Delay(10, ct);
            _time.Advance(interval);
        }

        await consumer;
        Assert.Equal([1, 2, 3], runs.Select(run => run.Number));
        Assert.All(runs, run => Assert.Equal(Pages, run.Results.Select(result => result.Url)));
        Assert.Equal(3, starts.Count);
        Assert.Equal(runs.Select(run => run.StartedAt), starts);
        Assert.All(starts.Zip(starts.Skip(1)), pair => Assert.Equal(interval, pair.Second - pair.First));
    }

    [Fact]
    public async Task RunAsync_ReportsFailedPagesInTheirRunAndKeepsScheduling()
    {
        var calls = 0;
        var scheduler = Scheduler((urls, _) =>
        {
            calls++;
            return Task.FromResult(Results(urls, url => calls > 1 || url == Pages[0]));
        });
        var ct = TestContext.Current.CancellationToken;

        var enumerator = scheduler.RunAsync(Pages, Schema, TimeSpan.FromMinutes(1), maxRuns: 2, cancellationToken: ct).GetAsyncEnumerator(ct);
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal((1, 1), (enumerator.Current.Succeeded, enumerator.Current.Failed));

        var next = enumerator.MoveNextAsync().AsTask();
        while (!next.IsCompleted)
        {
            await Task.Delay(10, ct);
            _time.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.True(await next);
        Assert.Equal((2, 0), (enumerator.Current.Succeeded, enumerator.Current.Failed));
        Assert.False(await enumerator.MoveNextAsync());
    }

    [Fact]
    public async Task RunAsync_WhenAPassOutlastsTheInterval_StartsTheNextOneAtOnce()
    {
        var calls = 0;
        var scheduler = Scheduler((urls, _) =>
        {
            if (++calls == 1)
            {
                _time.Advance(TimeSpan.FromMinutes(5));
            }

            return Task.FromResult(Results(urls, _ => true));
        });

        var runs = await scheduler
            .RunAsync(Pages, Schema, TimeSpan.FromMinutes(1), maxRuns: 2, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal([1, 2], runs.Select(run => run.Number));
    }

    [Fact]
    public async Task RunAsync_StopsWhileWaitingForTheNextPass()
    {
        using var cancellation = new CancellationTokenSource();
        var scheduler = Scheduler();

        var enumerator = scheduler.RunAsync(Pages, Schema, TimeSpan.FromHours(1), maxRuns: 5, cancellationToken: cancellation.Token).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Assert.True(await enumerator.MoveNextAsync());
        var waiting = enumerator.MoveNextAsync().AsTask();
        await Task.Delay(50, TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    [Fact]
    public async Task RunAsync_StopsWhileExtractingAndDoesNotStartAnotherPass()
    {
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        var scheduler = Scheduler(async (_, token) =>
        {
            calls++;
            // ReSharper disable once AccessToDisposedClosure - the run is awaited before the source is disposed
            await cancellation.CancelAsync();
            token.ThrowIfCancellationRequested();
            return [];
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => scheduler.RunAsync(Pages, Schema, TimeSpan.FromMinutes(1), maxRuns: 5, cancellationToken: cancellation.Token).ToListAsync(TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task RunAsync_DoesNotSwallowUnexpectedExceptions()
    {
        var scheduler = Scheduler((_, _) => throw new InvalidOperationException("boom"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => scheduler.RunAsync(Pages, Schema, TimeSpan.FromMinutes(1), maxRuns: 2, cancellationToken: TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken).AsTask());
    }

    [Theory]
    [InlineData(0, 1, 2)]
    [InlineData(-1, 1, 2)]
    [InlineData(60, 0, 2)]
    [InlineData(60, 1, 0)]
    public void RunAsync_RejectsAnUnboundedOrEmptySchedule(int seconds, int maxRuns, int pageCount)
    {
        var scheduler = Scheduler();

        Assert.ThrowsAny<ArgumentException>(() => scheduler.RunAsync(Pages.Take(pageCount), Schema, TimeSpan.FromSeconds(seconds), maxRuns, cancellationToken: TestContext.Current.CancellationToken));
    }
}
