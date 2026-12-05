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
        var schema = SchemaJson.Parse("""{"type":"object","required":["size"],"properties":{"size":{"type":["string","null"],"enum":["S","M",null]}}}""");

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
        var schema = SchemaJson.Parse("""{"type":"object","required":["url"],"properties":{"url":{"type":["string","null"],"format":"uri"}}}""");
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
        var schema = SchemaJson.Parse("""{"type":"object","required":["sku"],"properties":{"sku":{"type":["string","null"],"pattern":"^[A-Z]{2}-\\d+$"}}}""");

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
            {"type":"object","required":["products"],"properties":{"products":{"type":"array","items":{"type":"object","additionalProperties":false,
              "required":["name","url","price","sku"],"properties":{"name":{"type":"string"},"url":{"type":"string","format":"uri"},
              "price":{"type":["number","null"],"minimum":0},"sku":{"type":["string","null"],"pattern":"^[A-Z0-9-]+$"}}}}}}
            """);

        Assert.Empty(JsonSchemaChecker.Check(Json("""
            {"products":[{"name":"A","url":"https://shop.test/a","price":9.5,"sku":"A-1"},{"name":"B","url":"https://shop.test/b","price":null,"sku":null}]}
            """), schema));

        var problems = JsonSchemaChecker.Check(Json("""
            {"products":[{"name":"A","url":"https://shop.test/a","price":-1,"sku":null},{"name":"B","url":"/b","price":null,"sku":"b 2"},{"name":"C","link":"https://shop.test/c","price":null,"sku":null}]}
            """), schema);

        Assert.Equal(5, problems.Count);
        Assert.Contains(problems, problem => problem.StartsWith("$.products[0].price ", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.StartsWith("$.products[1].url ", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.StartsWith("$.products[1].sku ", StringComparison.Ordinal));
        Assert.Contains("$.products[2].url is required.", problems);
        Assert.Contains("$.products[2].link is not allowed by the schema.", problems);
    }

    [Fact]
    public void Check_LeavesValueKeywordViolationsOnOptionalPropertiesToObserve()
    {
        var schema = SchemaJson.Parse("""
            {"type":"object","required":["id"],"properties":{"id":{"type":"string","pattern":"^[a-z]+$"},
              "size":{"type":["string","null"],"enum":["S","M"]},"price":{"type":["number","null"],"minimum":50,"maximum":5000},
              "url":{"type":["string","null"],"format":"uri"},"title":{"type":["string","null"],"pattern":"\\S+\\s+\\S","minLength":3}}}
            """);
        var data = Json("""{"id":"abc","size":"XL","price":3,"url":"nope","title":"x"}""");

        Assert.Empty(JsonSchemaChecker.Check(data, schema));
        Assert.Equal(["enum", "minimum", "format", "minLength", "pattern"], JsonSchemaChecker.Observe(data, schema).Issues.Select(issue => issue.Keyword));
        Assert.Single(JsonSchemaChecker.Check(Json("""{"id":"ABC"}"""), schema));
    }

    [Fact]
    public void Check_KeepsStructureHardOnOptionalProperties()
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"price":{"type":["number","null"],"minimum":5},"tags":{"type":["array","null"],"items":{"type":"string"}}}}""");

        Assert.Single(JsonSchemaChecker.Check(Json("""{"price":"cheap"}"""), schema));
        Assert.Single(JsonSchemaChecker.Check(Json("""{"tags":[1]}"""), schema));
    }

    [Fact]
    public void Check_InheritsSoftnessFromAnOptionalListIntoItsItems()
    {
        var schema = SchemaJson.Parse("""
            {"type":"object","properties":{"products":{"type":["array","null"],"items":{"type":"object","required":["name"],
              "properties":{"name":{"type":"string","maxLength":3}}}}}}
            """);
        var data = Json("""{"products":[{"name":"Widget"}]}""");

        Assert.Empty(JsonSchemaChecker.Check(data, schema));
        var issue = Assert.Single(JsonSchemaChecker.Observe(data, schema).Issues);
        Assert.Equal(("$.products[].name", "maxLength"), (issue.Path, issue.Keyword));
    }

    [Fact]
    public void Check_KeepsValueKeywordsInsideAlternativesHard()
    {
        var schema = SchemaJson.Parse("""
            {"type":"object","properties":{"size":{"oneOf":[{"type":"integer","minimum":10},{"type":"string","maxLength":2}]}}}
            """);

        Assert.Empty(JsonSchemaChecker.Check(Json("""{"size":12}"""), schema));
        Assert.Single(JsonSchemaChecker.Check(Json("""{"size":3}"""), schema));
        Assert.Single(JsonSchemaChecker.Check(Json("""{"size":"long"}"""), schema));
    }

    [Theory]
    [InlineData("minLength", 3, "\"ab\"", false)]
    [InlineData("minLength", 3, "\"abc\"", true)]
    [InlineData("maxLength", 3, "\"abcd\"", false)]
    [InlineData("maxLength", 3, "\"abc\"", true)]
    [InlineData("maxLength", 2, "\"😀😀\"", true)]
    [InlineData("minLength", 3, "\"😀😀\"", false)]
    [InlineData("minLength", 1, "null", true)]
    [InlineData("minItems", 2, "[1]", false)]
    [InlineData("minItems", 2, "[1,2]", true)]
    [InlineData("maxItems", 1, "[1,2]", false)]
    [InlineData("maxItems", 2, "[1,2]", true)]
    [InlineData("minItems", 1, "null", true)]
    public void Check_EnforcesLengthAndSizeKeywordsOnRequiredValues(string keyword, int bound, string value, bool valid)
    {
        var schema = SchemaJson.Parse($$"""{"type":["string","array","null"],"{{keyword}}":{{bound}}}""");

        Assert.Equal(valid, JsonSchemaChecker.Check(Json(value), schema).Count == 0);
    }

    [Fact]
    public void Observe_RecordsLengthAndSizeViolationsOnOptionalValues()
    {
        var schema = SchemaJson.Parse("""
            {"type":"object","properties":{"title":{"type":["string","null"],"minLength":3},"images":{"type":["array","null"],"minItems":1,"maxItems":2}}}
            """);

        var quality = JsonSchemaChecker.Observe(Json("""{"title":"😀😀","images":[]}"""), schema);

        Assert.Equal([("$.title", "minLength"), ("$.images", "minItems")], quality.Issues.Select(issue => (issue.Path, issue.Keyword)));
        Assert.Empty(JsonSchemaChecker.Observe(Json("""{"title":null,"images":null}"""), schema).Issues);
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

    private static readonly JsonElement CatalogSchema = SchemaJson.Parse("""
        {"type":"object","properties":{
          "title":{"type":["string","null"],"pattern":"\\S+\\s+\\S"},
          "items":{"type":["array","null"],"items":{"type":"object","properties":{
            "sku":{"type":["string","null"]},"price":{"type":["number","null"],"minimum":1,"maximum":500},
            "sizes":{"type":["array","null"],"items":{"type":["string","null"]}}}}}}}
        """);

    private static FieldObservation Field(ExtractionQuality quality, string path) => Assert.Single(quality.Fields, field => field.Path == path);

    [Fact]
    public void Observe_FoldsListItemsIntoOnePathAndReportsPartlyFilledFields()
    {
        var quality = JsonSchemaChecker.Observe(
            Json("""{"title":"Blue mug","items":[{"sku":"A-1","price":12,"sizes":["S","M"]},{"sku":" ","price":null,"sizes":[]},{"price":7}]}"""),
            CatalogSchema);

        Assert.Equal(["$.title", "$.items[].sku", "$.items[].price", "$.items[].sizes[]", "$.items[].sizes", "$.items"], quality.FilledPaths);
        Assert.Equal((3, 1, FillLevel.Partial), (Field(quality, "$.items[].sku").Count, Field(quality, "$.items[].sku").Filled, Field(quality, "$.items[].sku").Fill));
        Assert.Equal((3, 2), (Field(quality, "$.items[].price").Count, Field(quality, "$.items[].price").Filled));
        Assert.Equal((2, 2, FillLevel.Full), (Field(quality, "$.items[].sizes[]").Count, Field(quality, "$.items[].sizes[]").Filled, Field(quality, "$.items[].sizes[]").Fill));
        Assert.Equal(FillLevel.Full, Field(quality, "$.title").Fill);
        Assert.Empty(quality.Issues);
    }

    [Theory]
    [InlineData("""{"v":null}""")]
    [InlineData("""{"v":"  "}""")]
    [InlineData("""{"v":[]}""")]
    [InlineData("""{"v":[null,""]}""")]
    [InlineData("""{"v":{}}""")]
    [InlineData("""{"v":true}""")]
    [InlineData("""{"v":false}""")]
    public void Observe_ReportsEmptyValuesAndBooleansAsNotFilled(string json)
    {
        var quality = JsonSchemaChecker.Observe(Json(json), SchemaJson.Parse("{}"));

        Assert.Equal(FillLevel.Empty, Field(quality, "$.v").Fill);
        Assert.Empty(quality.FilledPaths);
    }

    [Fact]
    public void Observe_KeepsOneEntryPerPathHoweverLongTheList()
    {
        var items = string.Join(",", Enumerable.Range(0, 500).Select(index => $$"""{"sku":"S-{{index}}","price":{{index % 50 + 1}}}"""));

        var quality = JsonSchemaChecker.Observe(Json($$"""{"items":[{{items}}]}"""), CatalogSchema);

        Assert.Equal(["$.items[].sku", "$.items[].price", "$.items"], quality.Fields.Select(field => field.Path));
        Assert.Equal(500, Field(quality, "$.items[].sku").Count);
    }

    [Fact]
    public void Observe_KeepsOnlyAHashAndALengthBucketOfLongText()
    {
        var description = string.Concat(Enumerable.Repeat("A sturdy ceramic mug that keeps coffee warm. ", 100));
        var schema = SchemaJson.Parse("{}");

        var quality = JsonSchemaChecker.Observe(Json($$"""{"description":"{{description}}"}"""), schema);
        var same = JsonSchemaChecker.Observe(Json($$"""{"description":"{{description}}"}"""), schema);
        var other = JsonSchemaChecker.Observe(Json($$"""{"description":"{{description}}!"}"""), schema);

        var field = Field(quality, "$.description");
        Assert.Equal(8192, field.LengthBucket);
        Assert.Matches("^[0-9a-f]{16}$", field.Fingerprint);
        Assert.Equal(field.Fingerprint, Field(same, "$.description").Fingerprint);
        Assert.NotEqual(field.Fingerprint, Field(other, "$.description").Fingerprint);
        Assert.DoesNotContain("ceramic", quality.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("ceramic", JsonSerializer.Serialize(quality), StringComparison.Ordinal);
    }

    [Fact]
    public void Observe_TellsListsApartByTheirItems()
    {
        var first = JsonSchemaChecker.Observe(Json("""{"items":[{"sku":"A"},{"sku":"B"}]}"""), CatalogSchema);
        var second = JsonSchemaChecker.Observe(Json("""{"items":[{"sku":"A"},{"sku":"C"}]}"""), CatalogSchema);

        Assert.NotEqual(Field(first, "$.items[].sku").Fingerprint, Field(second, "$.items[].sku").Fingerprint);
        Assert.Equal(Field(first, "$.items").Fingerprint, Field(second, "$.items").Fingerprint);
    }

    [Fact]
    public void Observe_RecordsKeywordViolationsWithPathAndReasonWithoutTheValue()
    {
        var quality = JsonSchemaChecker.Observe(
            Json("""{"title":"Mug","items":[{"price":900},{"price":12},{"price":0.5}]}"""),
            CatalogSchema);

        var title = Assert.Single(quality.Issues, issue => issue.Path == "$.title");
        Assert.Equal(("pattern", 1), (title.Keyword, title.Count));
        Assert.DoesNotContain("Mug", title.Reason, StringComparison.Ordinal);
        Assert.Equal(1, Assert.Single(quality.Issues, issue => issue.Keyword == "maximum").Count);
        Assert.Equal(1, Assert.Single(quality.Issues, issue => issue.Keyword == "minimum").Count);
        Assert.All(quality.Issues.Where(issue => issue.Keyword != "pattern"), issue => Assert.Equal("$.items[].price", issue.Path));
        Assert.Equal((3, 1), (Field(quality, "$.items[].price").Count, Field(quality, "$.items[].price").Valid));
        Assert.Equal(0, Field(quality, "$.title").Valid);
    }

    [Fact]
    public void Observe_FollowsReferencesAndTheMatchingAlternative()
    {
        var schema = SchemaJson.Parse("""
            {"type":"object","$defs":{"code":{"type":"string","enum":["A","B"]}},"properties":{
              "code":{"$ref":"#/$defs/code"},
              "size":{"anyOf":[{"type":"number","maximum":10},{"type":"string","format":"date"}]}}}
            """);

        var quality = JsonSchemaChecker.Observe(Json("""{"code":"Z","size":"not a date"}"""), schema);

        Assert.Equal(["enum"], quality.Issues.Where(issue => issue.Path == "$.code").Select(issue => issue.Keyword));
        Assert.DoesNotContain(quality.Issues, issue => issue.Path == "$.size");
    }
}
