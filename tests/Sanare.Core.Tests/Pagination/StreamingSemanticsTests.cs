using Sanare.Abstractions;
using Sanare.Abstractions.Plans;
using Sanare.Core.Fixtures;
using Sanare.Core.Runtime;
using Sanare.Core.Schema;
using Sanare.Core.Schema.Coercion;
using Sanare.Core.Schema.Materialization;

namespace Sanare.Core.Tests.Pagination;

public sealed class StreamingSemanticsTests
{
    private const string SourceId = "lenovo-com/tablet-lister";
    private static readonly Uri Start = new("https://www.lenovo.example/tablets?page=1");

    [Fact]
    public async Task StreamAsync_replays_the_three_lenovo_pages_in_order_without_duplicates()
    {
        var fixtures = new CountingFixtures(Pages("tablet-lister-page1.html", "tablet-lister-page2.html", "tablet-lister-page3.html", "tablet-lister-empty-page.html"));

        var items = await Collect(CreateRunner(fixtures));

        Assert.Equal(["Lenovo Yoga Tab Gen 2", "Lenovo Tab M9", "Lenovo Tab P12", "Lenovo Tab X1"], items.Select(static item => item.Value.Name));
        Assert.Equal([1, 1, 2, 3], items.Select(static item => item.PageNumber));
        Assert.Equal(items.Count, items.Select(static item => item.Value.Url).Distinct().Count());
        Assert.Equal(4, fixtures.Requests.Count);
    }

    [Fact]
    public async Task StreamAsync_stops_with_the_earlier_pages_when_page_four_repeats_page_one()
    {
        var fixtures = new CountingFixtures(Pages("tablet-lister-page1.html", "tablet-lister-page2.html", "tablet-lister-page3.html", "tablet-lister-loop-page4.html"));

        var items = await Collect(CreateRunner(fixtures));

        Assert.Equal(4, items.Count);
        Assert.Equal(4, fixtures.Requests.Count);
    }

    [Fact]
    public async Task StreamAsync_issues_exactly_one_fetch_when_the_consumer_stops_inside_the_first_page()
    {
        var firstPage = string.Concat(Enumerable.Range(0, 24).Select(static i => $"<li class='product-tile'><a href='/p/{i}'><span class='product-name'>Tablet {i}</span></a></li>"));
        var fixtures = new CountingFixtures(new Dictionary<string, string>
        {
            [Start.AbsoluteUri] = firstPage,
            ["https://www.lenovo.example/tablets?page=2"] = "<li class='product-tile'><a href='/p/99'><span class='product-name'>Later</span></a></li>",
        });
        var taken = 0;

        await foreach (var _ in CreateRunner(fixtures).StreamAsync<Tablet>(Request()))
        {
            if (++taken == 20)
            {
                break;
            }
        }

        Assert.Equal(20, taken);
        Assert.Equal([Start.AbsoluteUri], fixtures.Requests);
    }

    [Fact]
    public async Task StreamAsync_keeps_the_items_already_delivered_when_a_later_page_is_missing()
    {
        var fixtures = new CountingFixtures(Pages("tablet-lister-page1.html", "tablet-lister-page2.html"));

        var items = await Collect(CreateRunner(fixtures));

        Assert.Equal(3, items.Count);
        Assert.Equal(3, fixtures.Requests.Count);
    }

    [Fact]
    public async Task StreamAsync_applies_the_requested_item_cap_without_fetching_another_page()
    {
        var fixtures = new CountingFixtures(Pages("tablet-lister-page1.html", "tablet-lister-page2.html", "tablet-lister-page3.html"));
        var items = new List<ScrapeItem<Tablet>>();

        await foreach (var item in CreateRunner(fixtures).StreamAsync<Tablet>(Request() with { MaxItems = 2 }))
        {
            items.Add(item);
        }

        Assert.Equal(2, items.Count);
        Assert.Single(fixtures.Requests);
    }

    [Fact]
    public async Task StreamAsync_stops_without_a_further_fetch_when_cancelled_during_the_first_page()
    {
        var fixtures = new CountingFixtures(Pages("tablet-lister-page1.html", "tablet-lister-page2.html", "tablet-lister-page3.html"));
        using var cancellation = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in CreateRunner(fixtures).StreamAsync<Tablet>(Request(), cancellation.Token))
            {
                await cancellation.CancelAsync();
            }
        });

        Assert.Single(fixtures.Requests);
    }

    [Fact]
    public async Task StreamAsync_throws_a_stream_exception_when_no_plan_is_registered()
    {
        var runner = new FixtureScrapeRunner(
            new InMemoryExtractionPlanProvider(new Dictionary<string, ExtractionPlan>()),
            new CountingFixtures(new Dictionary<string, string>()),
            new SchemaDeriver(), new PlanExecutor(new TypeCoercer()), new SchemaValidator(), new DocumentMaterializer());

        var exception = await Assert.ThrowsAsync<ScrapeStreamException>(async () => await Collect(runner));

        Assert.Equal(ScrapeStatus.NoPlanAvailable, exception.Status);
    }

    [Fact]
    public async Task StreamAsync_throws_fixture_not_found_when_the_first_page_is_missing()
    {
        var runner = CreateRunner(new CountingFixtures(new Dictionary<string, string>()));

        var exception = await Assert.ThrowsAsync<ScrapeStreamException>(async () => await Collect(runner));

        Assert.Equal(ScrapeStatus.FixtureNotFound, exception.Status);
    }

    private static ScrapeRequest Request() => new() { Url = Start, SourceId = SourceId };

    private static async Task<List<ScrapeItem<Tablet>>> Collect(FixtureScrapeRunner runner)
    {
        var items = new List<ScrapeItem<Tablet>>();
        await foreach (var item in runner.StreamAsync<Tablet>(Request()))
        {
            items.Add(item);
        }

        return items;
    }

    private static Dictionary<string, string> Pages(params string[] files) =>
        files.Select((file, index) => (Url: $"https://www.lenovo.example/tablets?page={index + 1}", Body: File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Data", "lenovo-com", file))))
            .ToDictionary(static page => page.Url, static page => page.Body);

    private static FixtureScrapeRunner CreateRunner(CountingFixtures fixtures) => new(
        new InMemoryExtractionPlanProvider(new Dictionary<string, ExtractionPlan>
        {
            [InMemoryExtractionPlanProvider.Key(SourceId, typeof(Tablet))] = Plan(),
        }),
        fixtures, new SchemaDeriver(), new PlanExecutor(new TypeCoercer()), new SchemaValidator(), new DocumentMaterializer());

    private static ExtractionPlan Plan() => new()
    {
        PlanVersion = ExtractionPlan.CurrentPlanVersion,
        SourceId = SourceId,
        SchemaName = nameof(Tablet),
        SchemaVersion = 1,
        SchemaHash = string.Empty,
        Culture = "en-US",
        Tier = AcquisitionTier.Html,
        Acquisition = new AcquisitionSpec(AcquisitionMethod.Get, Start.AbsoluteUri, new Dictionary<string, string>(), null, []),
        Root = "li.product-tile",
        Pagination = new PaginationSpec(PaginationStrategy.PageNumber, MaxPages: 10, ItemKey: "/Url", UrlTemplate: "https://www.lenovo.example/tablets?page={page}"),
        Fields =
        [
            new FieldPlan("/Name", true, "string", [new LocatorStep(PlanOperation.Text, [".product-name"])], [new TransformStep(PlanOperation.Trim, [])]),
            new FieldPlan("/Url", true, "string", [new LocatorStep(PlanOperation.Attribute, ["a", "href"])], []),
        ],
        Provenance = new PlanProvenance("test", "none", 1, [], 1d, DateTimeOffset.UnixEpoch),
    };

    private sealed class Tablet
    {
        public string Name { get; set; } = string.Empty;

        public string Url { get; set; } = string.Empty;
    }

    private sealed class CountingFixtures(IReadOnlyDictionary<string, string> pages) : IFixtureContentProvider
    {
        public List<string> Requests { get; } = [];

        public bool TryGet(string sourceId, Uri url, out string html)
        {
            Requests.Add(url.AbsoluteUri);
            return pages.TryGetValue(url.AbsoluteUri, out html!);
        }
    }
}
