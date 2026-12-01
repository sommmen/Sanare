using Sanare.Abstractions;
using Sanare.Abstractions.Diagnostics;
using Sanare.Abstractions.Plans;
using Sanare.Core.Pagination;
using Sanare.Core.Runtime;
using Sanare.Core.Schema;
using Sanare.Core.Schema.Coercion;

namespace Sanare.Core.Tests.Pagination;

public sealed class PaginationDriverTests
{
    private static readonly Uri Start = new("https://example.test/items?page=1");
    private readonly SchemaDescriptor _schema = new SchemaDeriver().Derive<Product>();

    [Fact]
    public async Task Streams_three_pages_in_order_and_deduplicates_overlap()
    {
        var source = new Pages(
            "<div class='item'>A</div><div class='item'>B</div>",
            "<div class='item'>B</div><div class='item'>C</div>",
            "<div class='item'>D</div><span class='total'>3</span>");
        var request = Request(source, new PaginationSpec(PaginationStrategy.PageNumber, ItemKey: "/Name", UrlTemplate: "?page={page}", TotalPagesLocator: ".total"));
        var driver = Driver();

        var items = await Collect(driver, request);
        var summary = await driver.GetSummaryAsync(request.RunId);

        Assert.Equal(["A", "B", "C", "D"], items.Select(Value));
        Assert.Equal([1, 1, 2, 3], items.Select(x => x.PageNumber));
        Assert.Equal(3, source.Requests.Count);
        Assert.Equal(PaginationTerminationReason.Completed, summary!.TerminationReason);
        Assert.Equal(1, summary.ItemsDeduped);
    }

    [Fact]
    public async Task Repeated_fingerprint_is_loop_but_distinct_all_seen_page_completes()
    {
        var repeat = new Pages("<div class='item'>A</div><div class='item'>B</div>", "<div class='item'>A</div><div class='item'>B</div>");
        var request = Request(repeat, PageSpec());
        var driver = Driver();
        Assert.Equal(2, (await Collect(driver, request)).Count);
        var summary = await driver.GetSummaryAsync(request.RunId);
        Assert.Equal(PaginationTerminationReason.LoopDetected, summary!.TerminationReason);
        Assert.Contains(summary.Diagnostics, d => d.Code == "SNR-PAG-002");

        var overlap = new Pages("<div class='item'>A</div><div class='item'>B</div>", "<div class='item'>B</div><div class='item'>A</div>");
        request = Request(overlap, PageSpec());
        Assert.Equal(2, (await Collect(driver, request)).Count);
        summary = await driver.GetSummaryAsync(request.RunId);
        Assert.Equal(PaginationTerminationReason.Completed, summary!.TerminationReason);
        Assert.Equal(2, summary.ItemsDeduped);
    }

    [Fact]
    public async Task Cross_origin_next_link_ends_the_run_with_the_items_so_far()
    {
        var source = new Pages("<div class='item'>A</div><a class='next' href='https://elsewhere.test/page2'>next</a>", "<div class='item'>B</div>");
        var request = Request(source, new PaginationSpec(PaginationStrategy.NextLink, NextSelector: ".next", ItemKey: "/Name"));
        var driver = Driver();

        var items = await Collect(driver, request);
        var summary = await driver.GetSummaryAsync(request.RunId);

        Assert.Equal(["A"], items.Select(Value));
        Assert.Single(source.Requests);
        Assert.Equal(PaginationTerminationReason.PageFailed, summary!.TerminationReason);
        Assert.Contains(summary.Diagnostics, d => d.Code == "SNR-PAG-001");
    }
    [Fact]
    public async Task Breaking_enumeration_is_lazy_and_summary_is_retained()
    {
        var source = new Pages(string.Concat(Enumerable.Range(0, 24).Select(i => $"<div class='item'>{i}</div>")), "<div class='item'>later</div>");
        var request = Request(source, PageSpec());
        var driver = Driver();
        var count = 0;
        await foreach (var _ in driver.StreamAsync(request))
        {
            if (++count == 20) break;
        }

        Assert.Single(source.Requests);
        var summary = await driver.GetSummaryAsync(request.RunId);
        Assert.Equal(20, summary!.ItemsYielded);
        Assert.Equal(PaginationTerminationReason.Cancelled, summary.TerminationReason);
    }

    [Fact]
    public async Task Page_and_item_caps_preserve_items_and_status()
    {
        var driver = Driver();
        var source = new Pages("<div class='item'>A</div>", "<div class='item'>B</div>", "<div class='item'>C</div>");
        var request = Request(source, PageSpec(), PaginationPolicy.PageNumber(maxPages: 2));
        Assert.Equal(2, (await Collect(driver, request)).Count);
        var summary = await driver.GetSummaryAsync(request.RunId);
        Assert.Equal(PaginationTerminationReason.PaginationCapReached, summary!.TerminationReason);
        Assert.Equal(ScrapeStatus.PaginationCapReached, summary.Status);
        Assert.Contains(summary.Diagnostics, d => d.Code == "SNR-PAG-005");
        Assert.Equal(2, source.Requests.Count);

        source = new Pages("<div class='item'>A</div><div class='item'>B</div>", "<div class='item'>C</div><div class='item'>D</div>");
        request = Request(source, PageSpec(), PaginationPolicy.PageNumber(maxItems: 3) with { CapWasCallerRequested = false });
        Assert.Equal(3, (await Collect(driver, request)).Count);
        summary = await driver.GetSummaryAsync(request.RunId);
        Assert.Equal(PaginationTerminationReason.ItemCapReached, summary!.TerminationReason);
        Assert.Equal(ScrapeStatus.PartialPagination, summary.Status);
        Assert.Contains(summary.Diagnostics, d => d.Code == "SNR-PAG-006");
    }

    [Fact]
    public async Task None_and_missing_key_behave_without_false_loops()
    {
        var source = new Pages("<div class='item'>A</div><div class='item'>B</div>");
        var request = Request(source, new PaginationSpec(PaginationStrategy.None, ItemKey: "/missing"), PaginationPolicy.None());
        var driver = Driver();
        Assert.Equal(2, (await Collect(driver, request)).Count);
        var summary = await driver.GetSummaryAsync(request.RunId);
        Assert.Equal(PaginationTerminationReason.Completed, summary!.TerminationReason);
        Assert.Contains(summary.Diagnostics, d => d.Code == "SNR-PAG-004");
        Assert.DoesNotContain(summary.Diagnostics, d => d.Code == "SNR-PAG-005");
    }

    [Fact]
    public async Task Failure_and_cancellation_preserve_prior_page_and_no_later_fetch()
    {
        var source = new Pages("<div class='item'>A</div>") { FailAt = 2 };
        var request = Request(source, PageSpec());
        var driver = Driver();
        Assert.Single(await Collect(driver, request));
        var summary = await driver.GetSummaryAsync(request.RunId);
        Assert.Equal(PaginationTerminationReason.PageFailed, summary!.TerminationReason);
        Assert.Equal(ScrapeStatus.PartialPagination, summary.Status);
        Assert.Contains(summary.Diagnostics, d => d.Code == "SNR-PAG-001" && d.Message.Contains("2"));

        using var cts = new CancellationTokenSource();
        source = new Pages("<div class='item'>A</div>") { CancelAt = 2, Cancellation = cts };
        request = Request(source, PageSpec());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Collect(driver, request, cts.Token));
        summary = await driver.GetSummaryAsync(request.RunId);
        Assert.Equal(PaginationTerminationReason.Cancelled, summary!.TerminationReason);
        Assert.Equal(2, source.Requests.Count);
    }

    [Fact]
    public async Task Plan_item_cap_is_applied_after_deduplication_across_pages()
    {
        var source = new Pages("<div class='item'>A</div><div class='item'>B</div>", "<div class='item'>A</div><div class='item'>C</div>");
        var spec = PageSpec() with { MaxItems = 3 };
        var request = Request(source, spec, PaginationPolicy.PageNumber(maxItems: 3));
        var driver = Driver();
        Assert.Equal(["A", "B", "C"], (await Collect(driver, request)).Select(Value));
        Assert.Equal(PaginationTerminationReason.ItemCapReached, (await driver.GetSummaryAsync(request.RunId))!.TerminationReason);
    }

    [Fact]
    public async Task Summary_cache_evicts_oldest_and_allows_run_id_reuse()
    {
        var driver = new PaginationDriver(new PlanExecutor(new TypeCoercer()), summaryCapacity: 2);
        var request = Request(new Pages("<div class='item'>A</div>"), new PaginationSpec(PaginationStrategy.None), PaginationPolicy.None());
        await Collect(driver, request);
        await Collect(driver, request with { PageSource = new Pages("<div class='item'>B</div>") });
        var other = Request(new Pages("<div class='item'>C</div>"), new PaginationSpec(PaginationStrategy.None), PaginationPolicy.None());
        await Collect(driver, other);
        Assert.NotNull(await driver.GetSummaryAsync(request.RunId));
        Assert.NotNull(await driver.GetSummaryAsync(other.RunId));
    }

    [Fact]
    public async Task Browser_strategy_is_rejected_before_fetch_and_limits_are_clamped()
    {
        var source = new Pages("<div class='item'>A</div>");
        var request = Request(source, new PaginationSpec(PaginationStrategy.LoadMoreButton), PaginationPolicy.LoadMoreButton());
        var driver = Driver();
        Assert.Empty(await Collect(driver, request));
        var summary = await driver.GetSummaryAsync(request.RunId);
        Assert.Equal(ScrapeStatus.PlanInvalid, summary!.Status);
        Assert.Contains(summary.Diagnostics, d => d.Code == "SNR-PAG-003");
        Assert.Empty(source.Requests);

        request = Request(source, new PaginationSpec(PaginationStrategy.None), PaginationPolicy.None() with { MaxPages = 20_000 });
        Assert.Single(await Collect(driver, request));
        summary = await driver.GetSummaryAsync(request.RunId);
        Assert.Contains(summary!.Diagnostics, d => d.Code == "SNR-API-003");
    }

    [Fact]
    public async Task Delay_is_injected_and_only_used_between_pages()
    {
        var source = new Pages("<div class='item'>A</div>", "<div class='item'>B</div>", "<div class='item'>C</div><span class='total'>3</span>");
        var clock = new RecordingClock();
        var driver = new PaginationDriver(new PlanExecutor(new TypeCoercer()), clock, () => 0.5);
        var request = Request(source, PageSpec() with { TotalPagesLocator = ".total" }) with
        {
            Policy = PaginationPolicy.PageNumber() with { InterPageDelay = TimeSpan.FromMilliseconds(750) },
        };
        Assert.Equal(3, (await Collect(driver, request)).Count);
        Assert.Equal([TimeSpan.FromMilliseconds(750), TimeSpan.FromMilliseconds(750)], clock.Delays);
    }

    [Fact]
    public void Policy_resolver_distinguishes_plan_cap_from_caller_cap()
    {
        var plan = Plan(PageSpec() with { MaxItems = 10 });
        var request = new ScrapeRequest { Url = Start, MaxItems = 20 };
        var resolved = PaginationPolicyResolver.Resolve(plan, request);
        Assert.Equal(10, resolved.MaxItems);
        Assert.False(resolved.CapWasCallerRequested);
        resolved = PaginationPolicyResolver.Resolve(plan, request with { MaxItems = 5 });
        Assert.Equal(5, resolved.MaxItems);
        Assert.True(resolved.CapWasCallerRequested);
    }

    private sealed class RecordingClock : TimeProvider
    {
        public List<TimeSpan> Delays { get; } = [];
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays.Add(dueTime);
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new TimerStub();
        }

        private sealed class TimerStub : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
    private PaginationRequest Request(Pages source, PaginationSpec spec, PaginationPolicy? policy = null) => new(
        Guid.NewGuid().ToString("N"), Plan(spec), _schema, Start, "example/items",
        (policy ?? PaginationPolicy.PageNumber()) with { InterPageDelay = TimeSpan.Zero }, source);

    private static PaginationDriver Driver() => new(new PlanExecutor(new TypeCoercer()));
    private static PaginationSpec PageSpec() => new(PaginationStrategy.PageNumber, ItemKey: "/Name", UrlTemplate: "?page={page}");
    private static string? Value(PaginationItem item) => item.Outcome.Values["/Name"] as string;
    private static async Task<List<PaginationItem>> Collect(IPaginationDriver driver, PaginationRequest request, CancellationToken token = default)
    {
        var result = new List<PaginationItem>();
        await foreach (var item in driver.StreamAsync(request, token)) result.Add(item);
        return result;
    }

    private static ExtractionPlan Plan(PaginationSpec spec) => new()
    {
        PlanVersion = ExtractionPlan.CurrentPlanVersion,
        SourceId = "example/items",
        SchemaName = "Product",
        SchemaVersion = 1,
        SchemaHash = "",
        Culture = "en-US",
        Tier = AcquisitionTier.Html,
        Acquisition = new AcquisitionSpec(AcquisitionMethod.Get, Start.AbsoluteUri, new Dictionary<string, string>(), null, []),
        Root = ".item",
        Pagination = spec,
        Fields = [new FieldPlan("/Name", false, "string", [new LocatorStep(PlanOperation.Text, [".item"])], [])],
        Provenance = new PlanProvenance("test", "none", 1, [], 1d, DateTimeOffset.UnixEpoch),
    };

    private sealed class Product { public string Name { get; set; } = ""; }

    private sealed class Pages(params string[] bodies) : IPageSource
    {
        public List<Uri> Requests { get; } = [];
        public int FailAt { get; init; }
        public int CancelAt { get; init; }
        public CancellationTokenSource? Cancellation { get; init; }
        public ValueTask<PageContent> GetAsync(Uri url, CancellationToken cancellationToken = default)
        {
            Requests.Add(url);
            if (Requests.Count == CancelAt)
            {
                Cancellation!.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (Requests.Count == FailAt) throw new PageFetchException("SNR-FIX-001", "missing");
            return ValueTask.FromResult(new PageContent(url, url, bodies[Requests.Count - 1], "text/html"));
        }
    }
}

