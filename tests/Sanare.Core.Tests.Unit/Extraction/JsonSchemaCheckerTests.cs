using System.Text.Json;
using Sanare.Core.Extraction;

namespace Sanare.Core.Tests.Unit.Extraction;

public class JsonSchemaCheckerTests
{
    private sealed record Product
    {
        public string? Name { get; init; }

        public decimal? Price { get; init; }

        public bool? InStock { get; init; }

        public int? Rating { get; init; }

        public List<string>? Tags { get; init; }
    }

    private static readonly JsonElement Schema = SchemaJson.Create<Product>();

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Check_AcceptsMatchingValuesAndNulls() =>
        Assert.Empty(JsonSchemaChecker.Check(Json("""{"name":"Widget","price":9.5,"inStock":null,"rating":4,"tags":["a"]}"""), Schema));

    [Theory]
    [InlineData("""{"price":"9.50"}""", "$.price")]
    [InlineData("""{"inStock":"yes"}""", "$.inStock")]
    [InlineData("""{"rating":4.5}""", "$.rating")]
    [InlineData("""{"tags":[1]}""", "$.tags[0]")]
    [InlineData("""[]""", "$")]
    public void Check_ReportsTheMistypedPath(string json, string path)
    {
        var problems = JsonSchemaChecker.Check(Json(json), Schema);

        Assert.Single(problems);
        Assert.StartsWith(path + " ", problems[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Check_ReportsMissingRequiredProperties()
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}""");

        Assert.Contains("$.id is required.", JsonSchemaChecker.Check(Json("{}"), schema));
    }

    [Fact]
    public void Check_ReportsValuesOutsideAnEnum()
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"size":{"type":["string","null"],"enum":["S","M",null]}}}""");

        Assert.Empty(JsonSchemaChecker.Check(Json("""{"size":"M"}"""), schema));
        Assert.Single(JsonSchemaChecker.Check(Json("""{"size":"XL"}"""), schema));
    }

    [Theory]
    [InlineData("""{"name":null,"tags":[],"title":"  "}""", true)]
    [InlineData("""{"name":null,"tags":[null]}""", true)]
    [InlineData("""{"name":null,"inStock":false}""", true)]
    [InlineData("""{"name":null,"inStock":true}""", true)]
    [InlineData("""{"inStock":true}""", false)]
    [InlineData("""{"rating":0}""", false)]
    [InlineData("""{"tags":["x"]}""", false)]
    public void IsEmpty_IgnoresBooleansWhenOtherFieldsExist(string json, bool empty) =>
        Assert.Equal(empty, JsonSchemaChecker.IsEmpty(Json(json)));

    [Fact]
    public void FilledPaths_ListsNonBooleanLeavesThatCarryData() =>
        Assert.Equal(
            ["$.name", "$.rating", "$.tags"],
            JsonSchemaChecker.FilledPaths(Json("""{"name":"Widget","price":null,"inStock":true,"rating":0,"tags":["a"],"ean":" "}""")));
}
