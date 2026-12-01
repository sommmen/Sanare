using System.Text;
using Sanare.Abstractions;
using Sanare.Abstractions.Plans;
using Sanare.Core.Acquisition;
using Sanare.Core.Fixtures;
using Sanare.Core.Pagination;
using Sanare.Core.Pagination.Dedupe;
using Sanare.Core.Pagination.Strategies;
using Sanare.Core.Runtime;

namespace Sanare.Core.Tests.Pagination;

public sealed class StrategyTests
{
    private static readonly Uri Url = new("https://example.test/items?page=1");

    [Fact]
    public void Next_link_prefers_rel_next_resolves_relative_and_refuses_self_reference()
    {
        var strategy = new NextLinkStrategy();
        var spec = new PaginationSpec(PaginationStrategy.NextLink, NextSelector: ".next");
        var result = strategy.ResolveNext(Context(spec, "<link rel='next' href='?page=2'><a class='next' href='?page=3'>next</a>"));
        Assert.Equal("https://example.test/items?page=2", result.Url!.AbsoluteUri);
        Assert.Equal(NextPageKind.End, strategy.ResolveNext(Context(spec, "<a class='next' href='?page=1'>next</a>")).Kind);
        Assert.Equal(NextPageKind.End, strategy.ResolveNext(Context(spec, "<p>no next</p>")).Kind);
        Assert.Equal(NextPageKind.Failed, strategy.ResolveNext(Context(spec, "<a class='next' href='javascript:alert(1)'>next</a>")).Kind);
    }

    [Fact]
    public void Page_number_total_and_offset_short_page_stop_without_extra_request()
    {
        var pages = new PageNumberStrategy();
        var spec = new PaginationSpec(PaginationStrategy.PageNumber, UrlTemplate: "?page={page}", TotalPagesLocator: ".total");
        Assert.Equal("https://example.test/items?page=2", pages.ResolveNext(Context(spec, "<span class='total'>3</span>")).Url!.AbsoluteUri);
        Assert.Equal(NextPageKind.End, pages.ResolveNext(Context(spec, "<span class='total'>3</span>", 3)).Kind);
        Assert.Equal(NextPageKind.End, pages.ResolveNext(Context(spec, "", count: 0)).Kind);
        Assert.Equal(NextPageKind.End, pages.ResolveNext(Context(spec with { TotalPagesLocator = "/total" }, "{\"total\": 3}", 3)).Kind);

        var offset = new OffsetStrategy();
        spec = new PaginationSpec(PaginationStrategy.Offset, UrlTemplate: "?offset={offset}&limit={limit}", Limit: 2);
        Assert.Equal("https://example.test/items?offset=2&limit=2", offset.ResolveNext(Context(spec, "", count: 2)).Url!.AbsoluteUri);
        Assert.Equal(NextPageKind.End, offset.ResolveNext(Context(spec, "", count: 1)).Kind);
    }

    [Fact]
    public void Cursor_escapes_tokens_and_detects_repetition()
    {
        var strategy = new CursorStrategy();
        var spec = new PaginationSpec(PaginationStrategy.Cursor, UrlTemplate: "?after={cursor}", CursorPointer: "/next~1token");
        var result = strategy.ResolveNext(Context(spec, "{\"next/token\":\"a&b\"}"));
        Assert.Equal("https://example.test/items?after=a%26b", result.Url!.AbsoluteUri);
        Assert.Equal(NextPageKind.Loop, strategy.ResolveNext(Context(spec, "{\"next/token\":\"a&b\"}", previous: "a&b")).Kind);
        Assert.Equal(NextPageKind.End, strategy.ResolveNext(Context(spec, "{\"next/token\":null}")).Kind);
        Assert.Equal(NextPageKind.Failed, strategy.ResolveNext(Context(spec, "<html></html>")).Kind);
    }

    [Fact]
    public void Fingerprints_distinguish_key_boundaries_and_key_extraction_trims()
    {
        Assert.NotEqual(PageFingerprint.Compute(["a\nb", "c"]), PageFingerprint.Compute(["a", "b\nc"]));
        var outcome = new ExtractionOutcome(new Dictionary<string, object?> { ["/Name"] = " A " }, [], new HashSet<string>(), true);
        Assert.Equal("A", ItemKeyExtractor.TryGetKey(outcome, "/Products/*/Name"));
        Assert.Null(ItemKeyExtractor.TryGetKey(outcome, "/missing"));
    }

    private static PageContext Context(PaginationSpec spec, string body, int page = 1, int count = 1, string? previous = null) =>
        new(Url, Url, body, page, count, spec, previous);
}

public sealed class PageSourceTests
{
    [Fact]
    public async Task Fixture_adapter_reports_missing_and_observes_cancellation()
    {
        var source = new FixturePageSource(new InMemoryFixtureContentProvider(new Dictionary<string, string>()), "example/items");
        var url = new Uri("https://example.test/items");
        var error = await Assert.ThrowsAsync<PageFetchException>(async () => await source.GetAsync(url));
        Assert.Equal("SNR-FIX-001", error.Code);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await source.GetAsync(url, cts.Token));
    }

    [Fact]
    public async Task Acquirer_adapter_preserves_options_and_decodes_charset()
    {
        var url = new Uri("https://example.test/items");
        var request = new AcquisitionRequest(url, "example/items", PageRole: "lister");
        var fake = new Acquirer();
        var source = new ContentAcquirerPageSource(fake, request);
        var next = new Uri("https://example.test/items?page=2");
        var content = await source.GetAsync(next);
        Assert.Equal("café", content.Body);
        Assert.Equal(next, fake.LastRequest!.Url);
        Assert.Equal("lister", fake.LastRequest.PageRole);
        fake.Fail = true;
        var error = await Assert.ThrowsAsync<PageFetchException>(async () => await source.GetAsync(next));
        Assert.Equal("SNR-ACQ-002", error.Code);
    }

    private sealed class Acquirer : IContentAcquirer
    {
        public AcquisitionRequest? LastRequest { get; private set; }
        public bool Fail { get; set; }
        public ValueTask<AcquiredContent> AcquireAsync(AcquisitionRequest request, CancellationToken ct = default)
        {
            LastRequest = request;
            if (Fail) throw new AcquisitionException("SNR-ACQ-002", "failed");
            return ValueTask.FromResult(new AcquiredContent(request.Url, request.Url, 200, "text/html", Encoding.Latin1, Encoding.Latin1.GetBytes("café"), new Dictionary<string, string>(), ContentOrigin.Network, null, TimeSpan.Zero));
        }
    }
}

