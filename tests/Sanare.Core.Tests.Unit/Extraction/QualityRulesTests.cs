using System.Text.Json;
using Sanare.Core.Extraction;

namespace Sanare.Core.Tests.Unit.Extraction;

public sealed class QualityRulesTests
{
    private static readonly JsonElement Schema = SchemaJson.Parse("""
        {"type":"object","properties":{
          "battery":{"type":"object","properties":{"capacityMah":{"type":["integer","null"]}}},
          "price":{"type":["number","null"]},"discountPrice":{"type":["number","null"]},
          "items":{"type":["array","null"],"items":{"type":"object","properties":{"price":{"type":["number","null"]}}}}}}
        """);

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static FieldObservation Field(ExtractionQuality quality, string path) => Assert.Single(quality.Fields, field => field.Path == path);

    private static QualityRules Plausible() =>
        new QualityRules().Add("$.battery.capacityMah", value => value.GetInt32() is >= 1000 and <= 20000, "plausible mAh");

    [Fact]
    public void Observe_WhenAPathRuleFails_KeepsTheValueMarksItInvalidAndRecordsAnIssue()
    {
        var quality = JsonSchemaChecker.Observe(Json("""{"battery":{"capacityMah":12}}"""), Schema, Plausible());

        var field = Field(quality, "$.battery.capacityMah");
        Assert.Equal((1, 1, 0), (field.Count, field.Filled, field.Valid));
        var issue = Assert.Single(quality.Issues);
        Assert.Equal(("$.battery.capacityMah", "rule:plausible mAh", 1), (issue.Path, issue.Keyword, issue.Count));
        Assert.DoesNotContain("12", issue.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Observe_WhenAPathRulePasses_RecordsNoIssue()
    {
        var quality = JsonSchemaChecker.Observe(Json("""{"battery":{"capacityMah":4500}}"""), Schema, Plausible());

        Assert.Empty(quality.Issues);
        Assert.Equal(1, Field(quality, "$.battery.capacityMah").Valid);
    }

    [Fact]
    public void Observe_DoesNotJudgeAnEmptyOptionalPath()
    {
        var rules = new QualityRules().Add("$.battery.capacityMah", _ => throw new InvalidOperationException("must not run"), "never");

        var quality = JsonSchemaChecker.Observe(Json("""{"battery":{"capacityMah":null}}"""), Schema, rules);

        Assert.Empty(quality.Issues);
        Assert.Equal((0, 1), (Field(quality, "$.battery.capacityMah").Filled, Field(quality, "$.battery.capacityMah").Valid));
    }

    [Fact]
    public void Observe_AppliesAPathRuleToEveryItemOfAnArrayPath()
    {
        var rules = new QualityRules().Add("$.items[].price", value => value.GetDouble() > 0, "positive");

        var quality = JsonSchemaChecker.Observe(Json("""{"items":[{"price":5},{"price":-1},{"price":7}]}"""), Schema, rules);

        var field = Field(quality, "$.items[].price");
        Assert.Equal((3, 2), (field.Count, field.Valid));
        Assert.Equal(1, Assert.Single(quality.Issues).Count);
    }

    [Fact]
    public void Observe_WhenARuleThrows_CountsItAsFailedAndNothingEscapes()
    {
        var rules = new QualityRules().Add("$.battery.capacityMah", value => value.GetInt32() > 0, "positive");

        var quality = JsonSchemaChecker.Observe(Json("""{"battery":{"capacityMah":"lots"}}"""), Schema, rules);

        Assert.Equal(0, Field(quality, "$.battery.capacityMah").Valid);
        var issue = Assert.Single(quality.Issues);
        Assert.Equal("rule:positive", issue.Keyword);
        Assert.Contains("failed the rule 'positive'", issue.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("lots", issue.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Observe_WhenAValueBreaksASchemaKeywordAndARule_CountsItInvalidOnce()
    {
        var schema = SchemaJson.Parse("""{"type":"object","properties":{"price":{"type":"number","minimum":10}}}""");
        var rules = new QualityRules().Add("$.price", value => value.GetDouble() > 100, "premium");

        var quality = JsonSchemaChecker.Observe(Json("""{"price":5}"""), schema, rules);

        Assert.Equal(0, Field(quality, "$.price").Valid);
        Assert.Equal(["minimum", "rule:premium"], quality.Issues.Select(issue => issue.Keyword));
    }

    [Fact]
    public void Observe_WithARecordRule_ReportsItsIssuesAtThePathsTheyName()
    {
        var rules = new QualityRules().Add(record =>
            record.TryGetProperty("discountPrice", out var discount) && record.TryGetProperty("price", out var price)
            && discount.ValueKind == JsonValueKind.Number && price.ValueKind == JsonValueKind.Number
            && discount.GetDouble() >= price.GetDouble()
                ? [new QualityIssue("$.discountPrice", "The discount price should be below the price.")]
                : []);

        var bad = JsonSchemaChecker.Observe(Json("""{"price":10,"discountPrice":12}"""), Schema, rules);
        var good = JsonSchemaChecker.Observe(Json("""{"price":10,"discountPrice":8}"""), Schema, rules);

        var issue = Assert.Single(bad.Issues);
        Assert.Equal(("$.discountPrice", "rule", 1), (issue.Path, issue.Keyword, issue.Count));
        Assert.Equal(0, Field(bad, "$.discountPrice").Valid);
        Assert.Equal(1, Field(bad, "$.price").Valid);
        Assert.Empty(good.Issues);
        Assert.Equal(1, Field(good, "$.discountPrice").Valid);
    }

    [Fact]
    public void Observe_WhenARecordRuleThrows_RecordsOneIssueAtTheRoot()
    {
        var rules = new QualityRules().Add(_ => throw new InvalidOperationException("boom"));

        var quality = JsonSchemaChecker.Observe(Json("""{"price":10}"""), Schema, rules);

        var issue = Assert.Single(quality.Issues);
        Assert.Equal("$", issue.Path);
        Assert.Contains("boom", issue.Reason, StringComparison.Ordinal);
        Assert.Equal(1, Field(quality, "$.price").Valid);
    }

    [Fact]
    public void Observe_WithoutRules_MatchesObservingWithTheDefaultRules()
    {
        var data = Json("""{"battery":{"capacityMah":12},"price":10}""");

        Assert.Equal(
            JsonSerializer.Serialize(JsonSchemaChecker.Observe(data, Schema)),
            JsonSerializer.Serialize(JsonSchemaChecker.Observe(data, Schema, new QualityRules())));
    }
}
