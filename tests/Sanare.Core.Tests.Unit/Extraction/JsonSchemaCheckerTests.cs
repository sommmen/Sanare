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

    private static readonly JsonElement RequiredSchema = SchemaJson.Parse("""
        {"type":"object","required":["title","tags","onSale","rank"],"properties":{
          "title":{"type":["string","null"]},"tags":{"type":["array","null"],"items":{"type":["string","null"]}},
          "onSale":{"type":["boolean","null"]},"rank":{"type":["integer","null"]},"note":{"type":["string","null"]},
          "extras":{"type":["array","null"]}}}
        """);

    [Theory]
    [InlineData("""{"title":null,"tags":["a"],"onSale":true,"rank":1}""", "$.title")]
    [InlineData("""{"title":"","tags":["a"],"onSale":true,"rank":1}""", "$.title")]
    [InlineData("""{"title":" \t","tags":["a"],"onSale":true,"rank":1}""", "$.title")]
    [InlineData("""{"title":"A","tags":[],"onSale":true,"rank":1}""", "$.tags")]
    [InlineData("""{"title":"A","tags":[null,""],"onSale":true,"rank":1}""", "$.tags")]
    [InlineData("""{"title":"A","tags":["a"],"onSale":null,"rank":1}""", "$.onSale")]
    [InlineData("""{"title":"A","tags":["a"],"onSale":true,"rank":null}""", "$.rank")]
    public void EmptyRequired_ReportsARequiredValueThatIsPresentButEmpty(string json, string path)
    {
        Assert.Empty(JsonSchemaChecker.Check(Json(json), RequiredSchema));
        Assert.Equal([path], JsonSchemaChecker.EmptyRequired(Json(json), RequiredSchema));
    }

    [Fact]
    public void EmptyRequired_AcceptsFalseAndZeroAndIgnoresEmptyOptionalFields() =>
        Assert.Empty(JsonSchemaChecker.EmptyRequired(
            Json("""{"title":"A","tags":["a"],"onSale":false,"rank":0,"note":null,"extras":[]}"""), RequiredSchema));

    [Fact]
    public void EmptyRequired_ListsEveryEmptyPathAndLeavesAbsentKeysToCheck()
    {
        var value = Json("""{"title":null,"tags":[]}""");

        Assert.Equal(["$.title", "$.tags"], JsonSchemaChecker.EmptyRequired(value, RequiredSchema));
        Assert.Contains("$.onSale is required.", JsonSchemaChecker.Check(value, RequiredSchema));
    }

    [Fact]
    public void EmptyRequired_ChecksEachListItemThroughAReference()
    {
        var schema = SchemaJson.Parse("""
            {"type":"object","properties":{"products":{"type":"array","items":{"$ref":"#/$defs/product"}}},
             "$defs":{"product":{"type":"object","required":["name"],"properties":{"name":{"type":["string","null"]},"price":{"type":["number","null"]}}}}}
            """);

        Assert.Equal(
            ["$.products[1].name", "$.products[2].name"],
            JsonSchemaChecker.EmptyRequired(Json("""{"products":[{"name":"A"},{"name":null,"price":1},{"name":" "}]}"""), schema));
    }

    [Fact]
    public void EmptyRequired_FollowsTheAlternativeTheValueMatches()
    {
        var schema = SchemaJson.Parse("""
            {"anyOf":[{"type":"null"},{"type":"object","required":["id"],"properties":{"id":{"type":["string","null"]}}}]}
            """);

        Assert.Empty(JsonSchemaChecker.EmptyRequired(Json("null"), schema));
        Assert.Empty(JsonSchemaChecker.EmptyRequired(Json("""{"id":"x"}"""), schema));
        Assert.Equal(["$.id"], JsonSchemaChecker.EmptyRequired(Json("""{"id":""}"""), schema));
    }

    [Fact]
    public void EmptyRequired_SkipsExemptPaths() =>
        Assert.Equal(
            ["$.title"],
            JsonSchemaChecker.EmptyRequired(Json("""{"title":null,"tags":null,"onSale":true,"rank":1}"""), RequiredSchema, ["$.tags"]));

    [Fact]
    public void Check_ReportsValuesOutsideAnEnum()
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"size":{"type":["string","null"],"enum":["S","M",null]}}}""");

        Assert.Empty(JsonSchemaChecker.Check(Json("""{"size":"M"}"""), schema));
        Assert.Single(JsonSchemaChecker.Check(Json("""{"size":"XL"}"""), schema));
    }

    [Fact]
    public void Check_FollowsLocalReferences()
    {
        var schema = SchemaJson.Parse("""
            {"type":"object","properties":{"items":{"type":"array","items":{"$ref":"#/$defs/item"}}},
             "$defs":{"item":{"type":"object","properties":{"sku":{"type":"string"}},"required":["sku"]}}}
            """);

        Assert.Empty(JsonSchemaChecker.Check(Json("""{"items":[{"sku":"a"}]}"""), schema));
        Assert.Equal(["$.items[0].sku is required."], JsonSchemaChecker.Check(Json("""{"items":[{}]}"""), schema));
        Assert.Single(JsonSchemaChecker.Check(Json("""{"items":[{"sku":1}]}"""), schema));
    }

    [Theory]
    [InlineData("#/$defs/missing")]
    [InlineData("#/$defs/loop")]
    [InlineData("https://example.com/other.json")]
    public void Check_IgnoresReferencesItCannotFollow(string reference)
    {
        var schema = SchemaJson.Parse("""{"$ref":"REF","$defs":{"loop":{"$ref":"#/$defs/loop"}}}""".Replace("REF", reference, StringComparison.Ordinal));

        Assert.Empty(JsonSchemaChecker.Check(Json("1"), schema));
    }

    [Fact]
    public void Check_FinishesBranchingReferenceLoopsWithoutHanging()
    {
        var schema = SchemaJson.Parse("""{"$ref":"#/$defs/a","$defs":{"a":{"anyOf":[{"$ref":"#/$defs/a"},{"$ref":"#/$defs/a"}]}}}""");

        Assert.Empty(JsonSchemaChecker.Check(Json("1"), schema));
    }
    [Fact]
    public void Check_AcceptsTheRecursiveRootReference()
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"name":{"type":"string"},"children":{"type":"array","items":{"$ref":"#"}}}}""");

        Assert.Empty(JsonSchemaChecker.Check(Json("""{"name":"a","children":[{"name":"b","children":[]}]}"""), schema));
        Assert.Single(JsonSchemaChecker.Check(Json("""{"children":[{"children":[{"name":1}]}]}"""), schema));
    }

    [Theory]
    [InlineData("""{"v":"text"}""", 0)]
    [InlineData("""{"v":5}""", 0)]
    [InlineData("""{"v":true}""", 1)]
    public void Check_AnyOfNeedsOneMatchingSchema(string json, int problemCount)
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"v":{"anyOf":[{"type":"string"},{"type":"integer"}]}}}""");

        Assert.Equal(problemCount, JsonSchemaChecker.Check(Json(json), schema).Count);
    }

    [Theory]
    [InlineData("""{"v":3}""", 0)]
    [InlineData("""{"v":12}""", 0)]
    [InlineData("""{"v":10}""", 1)]
    [InlineData("""{"v":"x"}""", 1)]
    public void Check_OneOfNeedsExactlyOneMatchingSchema(string json, int problemCount)
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"v":{"oneOf":[{"type":"integer","maximum":10},{"type":"integer","minimum":10}]}}}""");

        Assert.Equal(problemCount, JsonSchemaChecker.Check(Json(json), schema).Count);
    }

    [Fact]
    public void Check_OneOfNamesTheFailureOfEachAlternative()
    {
        var schema = SchemaJson.Parse("""{"oneOf":[{"type":"string"},{"type":"integer"}]}""");

        var problem = Assert.Single(JsonSchemaChecker.Check(Json("true"), schema));

        Assert.Contains("matches none", problem, StringComparison.Ordinal);
        Assert.Contains("should be \"string\"", problem, StringComparison.Ordinal);
        Assert.Contains("should be \"integer\"", problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://example.com/a?b=1", true)]
    [InlineData("mailto:someone@example.com", true)]
    [InlineData("/relative/path", false)]
    [InlineData("example.com", false)]
    [InlineData("C:\\temp", false)]
    [InlineData("not a uri", false)]
    [InlineData("", false)]
    public void Check_ValidatesTheUriFormat(string value, bool valid)
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"url":{"type":["string","null"],"format":"uri"}}}""");
        var json = JsonSerializer.Serialize(new { url = value });

        Assert.Equal(valid, JsonSchemaChecker.Check(Json(json), schema).Count == 0);
        Assert.Empty(JsonSchemaChecker.Check(Json("""{"url":null}"""), schema));
    }

    [Theory]
    [InlineData("date", "2026-12-03", true)]
    [InlineData("date", "03-12-2026", false)]
    [InlineData("date-time", "2026-12-03T09:08:14Z", true)]
    [InlineData("date-time", "2026-12-03T09:08:14.5+01:00", true)]
    [InlineData("date-time", "2026-12-03T09:08:14.123456789Z", true)]
    [InlineData("date-time", "2026-12-03", false)]
    [InlineData("uri-reference", "/relative/path?q=1", true)]
    [InlineData("uri-reference", "a b", false)]
    [InlineData("email", "anything goes", true)]
    public void Check_ValidatesTheOtherKnownFormatsAndIgnoresUnknownOnes(string format, string value, bool valid)
    {
        var schema = SchemaJson.Parse($$"""{"type":"string","format":"{{format}}"}""");

        Assert.Equal(valid, JsonSchemaChecker.Check(Json(JsonSerializer.Serialize(value)), schema).Count == 0);
    }

    [Theory]
    [InlineData("minimum", "10", "10", true)]
    [InlineData("minimum", "10", "9.99", false)]
    [InlineData("maximum", "10", "10", true)]
    [InlineData("maximum", "10", "10.01", false)]
    [InlineData("exclusiveMinimum", "0", "0", false)]
    [InlineData("exclusiveMinimum", "0", "0.1", true)]
    [InlineData("exclusiveMaximum", "5", "5", false)]
    [InlineData("exclusiveMaximum", "5", "4", true)]
    [InlineData("maximum", "1e3", "2000", false)]
    [InlineData("exclusiveMinimum", "0", "1e-30", true)]
    [InlineData("maximum", "1e30", "1000000000000000000000000000001", false)]
    [InlineData("maximum", "1e30", "1000000000000000000000000000000", true)]
    [InlineData("minimum", "0.1", "0.10000000000000000000000000000000001", true)]
    [InlineData("maximum", "1", "1.00000000000000000000000000000001", false)]
    [InlineData("maximum", "1e400", "1e399", true)]
    public void Check_EnforcesNumericBounds(string keyword, string bound, string value, bool valid)
    {
        var schema = SchemaJson.Parse($$"""{"type":"number","{{keyword}}":{{bound}}}""");

        Assert.Equal(valid, JsonSchemaChecker.Check(Json(value), schema).Count == 0);
    }

    [Fact]
    public void Check_IgnoresBoundsAndPatternsOnNulls()
    {
        var schema = SchemaJson.Parse("""{"type":["integer","null"],"minimum":1,"pattern":"^x$"}""");

        Assert.Empty(JsonSchemaChecker.Check(Json("null"), schema));
    }

    [Theory]
    [InlineData("""{"sku":"AB-123"}""", true)]
    [InlineData("""{"sku":"ab-123"}""", false)]
    [InlineData("""{"sku":"AB-123 "}""", false)]
    [InlineData("""{"sku":null}""", true)]
    public void Check_MatchesPatternsAnywhereInTheString(string json, bool valid)
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"sku":{"type":["string","null"],"pattern":"^[A-Z]{2}-\\d+$"}}}""");

        Assert.Equal(valid, JsonSchemaChecker.Check(Json(json), schema).Count == 0);
    }

    [Theory]
    [InlineData("(")]
    [InlineData("^(a+)+$")]
    public void Check_IgnoresAPatternItCannotEvaluate(string pattern)
    {
        var schema = SchemaJson.Parse("""{"type":"string","pattern":"PATTERN"}""".Replace("PATTERN", pattern, StringComparison.Ordinal));

        Assert.Empty(JsonSchemaChecker.Check(Json("\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa!\""), schema));
    }

    [Theory]
    [InlineData("""{"oneOf":[false,{"type":"string"}]}""", "\"a\"", true)]
    [InlineData("""{"oneOf":[false,{"type":"string"}]}""", "1", false)]
    [InlineData("""{"anyOf":[false,{"type":"string"}]}""", "1", false)]
    public void Check_TreatsAFalseSchemaAsNeverMatching(string schemaJson, string value, bool valid) =>
        Assert.Equal(valid, JsonSchemaChecker.Check(Json(value), SchemaJson.Parse(schemaJson)).Count == 0);
    [Fact]
    public void Check_RejectsUndeclaredPropertiesWhenAdditionalPropertiesIsFalse()
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"title":{"type":"string"}},"additionalProperties":false}""");

        Assert.Empty(JsonSchemaChecker.Check(Json("""{"title":"a"}"""), schema));
        Assert.Equal(["$.titel is not allowed by the schema."], JsonSchemaChecker.Check(Json("""{"title":"a","titel":"b"}"""), schema));
    }

    [Fact]
    public void Check_ChecksUndeclaredPropertiesAgainstAnAdditionalPropertiesSchema()
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"id":{"type":"string"}},"additionalProperties":{"type":"integer"}}""");

        Assert.Empty(JsonSchemaChecker.Check(Json("""{"id":"x","a":1}"""), schema));
        Assert.Equal(["$.b should be \"integer\" but is the string \"y\"."], JsonSchemaChecker.Check(Json("""{"id":"x","b":"y"}"""), schema));
    }

    [Fact]
    public void Check_ValidatesAListPageOfProducts()
    {
        var schema = SchemaJson.Parse("""
            {"type":"object","properties":{"products":{"type":"array","items":{"type":"object","additionalProperties":false,
              "required":["name","url"],"properties":{"name":{"type":"string"},"url":{"type":"string","format":"uri"},
              "price":{"type":["number","null"],"minimum":0},"sku":{"type":["string","null"],"pattern":"^[A-Z0-9-]+$"}}}}}}
            """);

        Assert.Empty(JsonSchemaChecker.Check(Json("""
            {"products":[{"name":"A","url":"https://shop.test/a","price":9.5,"sku":"A-1"},{"name":"B","url":"https://shop.test/b","price":null,"sku":null}]}
            """), schema));

        var problems = JsonSchemaChecker.Check(Json("""
            {"products":[{"name":"A","url":"https://shop.test/a","price":-1},{"name":"B","url":"/b","sku":"b 2"},{"name":"C","link":"https://shop.test/c"}]}
            """), schema);

        Assert.Equal(5, problems.Count);
        Assert.Contains(problems, problem => problem.StartsWith("$.products[0].price ", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.StartsWith("$.products[1].url ", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.StartsWith("$.products[1].sku ", StringComparison.Ordinal));
        Assert.Contains("$.products[2].url is required.", problems);
        Assert.Contains("$.products[2].link is not allowed by the schema.", problems);
    }

    [Fact]
    public void Check_AcceptsAnEmptyListWhenTheSchemaAllowsIt()
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"products":{"type":"array","items":{"type":"object","required":["name"]}}}}""");

        Assert.Empty(JsonSchemaChecker.Check(Json("""{"products":[]}"""), schema));
    }

    [Fact]
    public void Check_ChecksALiveListSchemaGeneratedFromAType()
    {
        var schema = SchemaJson.Create<Listing>();

        Assert.Empty(JsonSchemaChecker.Check(Json("""{"products":[{"name":"A","price":1.5}],"nextPage":null}"""), schema));
        Assert.Single(JsonSchemaChecker.Check(Json("""{"products":[{"name":"A","price":"1.5"}]}"""), schema));
    }

    private sealed record Listing
    {
        public List<Product>? Products { get; init; }

        public Uri? NextPage { get; init; }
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
