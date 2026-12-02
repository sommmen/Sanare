using System.Text.Json;
using Sanare.Core.Extraction;

namespace Sanare.Core.Tests.Unit.Extraction;

public class WebPageExtractorTests
{
    private sealed record Product
    {
        public string? Name { get; init; }

        public decimal? Price { get; init; }

        public bool? InStock { get; init; }

        public int? Rating { get; init; }
    }

    [Fact]
    public void CreateSchema_DescribesEveryFieldAsNullable()
    {
        var properties = WebPageExtractor.CreateSchema<Product>().GetProperty("properties");

        foreach (var (name, type) in new[] { ("name", "string"), ("price", "number"), ("inStock", "boolean"), ("rating", "integer") })
        {
            var types = properties.GetProperty(name).GetProperty("type").EnumerateArray().Select(t => t.GetString()).ToList();
            Assert.Contains(type, types);
            Assert.Contains("null", types);
        }
    }

    [Fact]
    public void Submission_AcceptsMatchingArgumentsWithNulls()
    {
        var submission = new WebPageExtractor.Submission<Product>();

        var reply = submission.Accept("""{"name":"Widget","price":9.5,"inStock":null,"rating":4}""");

        Assert.Equal("accepted", reply);
        Assert.Equal(new Product { Name = "Widget", Price = 9.5m, InStock = null, Rating = 4 }, submission.Value);
    }

    [Fact]
    public void Submission_AcceptsNumbersSentAsStrings()
    {
        var submission = new WebPageExtractor.Submission<Product>();

        submission.Accept("""{"price":"9.5","rating":"4"}""");

        Assert.Equal(9.5m, submission.Value?.Price);
        Assert.Equal(4, submission.Value?.Rating);
    }

    [Fact]
    public void Submission_RejectsMistypedArgumentsAndAsksForACorrection()
    {
        var submission = new WebPageExtractor.Submission<Product>();

        var reply = submission.Accept("""{"inStock":"maybe"}""");

        Assert.StartsWith("rejected:", reply, StringComparison.Ordinal);
        Assert.Contains(WebPageExtractor.SubmitToolName, reply, StringComparison.Ordinal);
        Assert.Null(submission.Value);
        Assert.NotNull(submission.LastError);
    }

    [Fact]
    public void BuildPrompt_NamesThePageAndIncludesTheSchema()
    {
        var schema = WebPageExtractor.CreateSchema<Product>();

        var prompt = WebPageExtractor.BuildPrompt(new Uri("https://shop.example/widget"), schema);

        Assert.Contains("https://shop.example/widget", prompt, StringComparison.Ordinal);
        Assert.Contains(schema.GetRawText(), prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SubmitTool_HandsTheCallArgumentsToTheSubmission()
    {
        var submission = new WebPageExtractor.Submission<Product>();
        var tool = new SubmitTool("submit", "Submit.", WebPageExtractor.CreateSchema<Product>(), submission.Accept);

        var reply = await tool.InvokeAsync(
            new() { ["name"] = "Widget", ["inStock"] = true },
            TestContext.Current.CancellationToken);

        Assert.Equal("accepted", reply?.ToString());
        Assert.Equal("Widget", submission.Value?.Name);
        Assert.True(submission.Value?.InStock);
        Assert.Null(submission.Value?.Price);
    }
}
