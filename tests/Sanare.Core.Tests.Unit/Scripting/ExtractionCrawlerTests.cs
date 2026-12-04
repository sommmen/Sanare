using System.Text.Json;
using Sanare.Core.Scripting;

namespace Sanare.Core.Tests.Unit.Scripting;

public class ExtractionCrawlerTests
{
    private static readonly StoredScript Script = new("script.csx", "return \"{}\";", DateTimeOffset.UnixEpoch, [], "abc", [], null);

    private static ScriptedExtraction<JsonElement> Page(string json) =>
        new(JsonDocument.Parse(json).RootElement.Clone(), ExtractionSource.StoredScript, Script);

    private static Func<Uri, CancellationToken, Task<ScriptedExtraction<JsonElement>>> Site(Dictionary<string, string> pages, List<Uri>? requested = null) =>
        (url, _) =>
        {
            requested?.Add(url);
            return Task.FromResult(Page(pages[url.AbsoluteUri]));
        };

    private static Uri? Next(JsonElement data) =>
        data.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String ? new Uri(next.GetString()!, UriKind.RelativeOrAbsolute) : null;

    private static async Task<List<string>> CrawlAsync(Dictionary<string, string> pages, string start, int maxPages = 10)
    {
        var titles = new List<string>();
        await foreach (var page in ExtractionCrawler.ExtractPagesAsync(
            new Uri(start), Site(pages), Next, maxPages, TestContext.Current.CancellationToken))
        {
            titles.Add(page.Data.GetProperty("title").GetString()!);
        }

        return titles;
    }

    [Fact]
    public async Task ExtractPages_FollowsRelativeAndAbsoluteLinksUntilThereIsNoNextPage()
    {
        var pages = new Dictionary<string, string>
        {
            ["https://shop.example/list?page=1"] = """{"title":"one","next":"/list?page=2"}""",
            ["https://shop.example/list?page=2"] = """{"title":"two","next":"https://shop.example/list?page=3"}""",
            ["https://shop.example/list?page=3"] = """{"title":"three","next":null}""",
        };

        Assert.Equal(["one", "two", "three"], await CrawlAsync(pages, "https://shop.example/list?page=1"));
    }

    [Fact]
    public async Task ExtractPages_StopsAtMaxPages()
    {
        var pages = new Dictionary<string, string>
        {
            ["https://shop.example/1"] = """{"title":"one","next":"/2"}""",
            ["https://shop.example/2"] = """{"title":"two","next":"/3"}""",
            ["https://shop.example/3"] = """{"title":"three"}""",
        };

        Assert.Equal(["one", "two"], await CrawlAsync(pages, "https://shop.example/1", maxPages: 2));
    }

    [Fact]
    public async Task ExtractPages_StopsWhenALinkLoopsBackToAVisitedPage()
    {
        var pages = new Dictionary<string, string>
        {
            ["https://shop.example/1"] = """{"title":"one","next":"/2"}""",
            ["https://shop.example/2"] = """{"title":"two","next":"/1"}""",
        };

        Assert.Equal(["one", "two"], await CrawlAsync(pages, "https://shop.example/1"));
    }

    [Theory]
    [InlineData("https://other.example/2")]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://shop.example/2")]
    [InlineData("http://shop.example/2")]
    [InlineData("https://shop.example:8080/2")]
    [InlineData("//other.example/2")]
    public async Task ExtractPages_DoesNotLeaveTheStartHostSchemeOrPort(string link)
    {
        var requested = new List<Uri>();
        var pages = new Dictionary<string, string> { ["https://shop.example/1"] = $$"""{"title":"one","next":"{{link}}"}""" };

        await foreach (var _ in ExtractionCrawler.ExtractPagesAsync(
            new Uri("https://shop.example/1"), Site(pages, requested), Next, 10, TestContext.Current.CancellationToken))
        {
        }

        Assert.Equal([new Uri("https://shop.example/1")], requested);
    }

    [Fact]
    public async Task ExtractBatch_ReportsAFailingPageAndKeepsGoing()
    {
        var urls = new[] { new Uri("https://shop.example/a"), new Uri("https://shop.example/b"), new Uri("https://shop.example/c") };

        var results = await ExtractionCrawler.ExtractBatchAsync(
            urls,
            (url, _) => url.AbsolutePath == "/b"
                ? throw new ScriptBrokenException(ScriptFailure.NoData, "empty")
                : Task.FromResult(Page("""{"title":"ok"}""")),
            TestContext.Current.CancellationToken);

        Assert.Equal(urls, results.Select(result => result.Url));
        Assert.Equal([true, false, true], results.Select(result => result.Succeeded));
        Assert.IsType<ScriptBrokenException>(results[1].Failure);
    }

    [Fact]
    public async Task ExtractBatch_DoesNotSwallowUnexpectedExceptions()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => ExtractionCrawler.ExtractBatchAsync(
            [new Uri("https://shop.example/a")],
            (_, _) => throw new InvalidOperationException("boom"),
            TestContext.Current.CancellationToken));
    }
}
