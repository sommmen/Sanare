using System.Text.Json;
using System.Text.Json.Serialization;
using Sanare.Core.Extraction;

namespace Sanare.Core.Tests.Unit.Extraction;

public class SchemaJsonTests
{
    private sealed record Members
    {
        public required string Title { get; init; }

        [JsonRequired]
        public string Id { get; init; } = "";

        [JsonRequired]
        public string? Code { get; init; }

        public required string? Subtitle { get; init; }

        public string? Plain { get; init; }
    }

    // ReSharper disable NotAccessedPositionalProperty.Local - read reflectively by SchemaJson
    private sealed record Positional(string Name, decimal? Price, string? Sku = null);

    private sealed record Listing(List<Positional> Items, Positional? Featured);

    private sealed record Raw(JsonElement Data, string? Note);
    // ReSharper restore NotAccessedPositionalProperty.Local

    private static string[] Required(JsonElement schema) =>
        schema.TryGetProperty("required", out var required) ? [.. required.EnumerateArray().Select(name => name.GetString()!)] : [];

    [Fact]
    public void Create_ListsNonNullableRequiredAndJsonRequiredMembersOnly() =>
        Assert.Equal(["title", "id"], Required(SchemaJson.Create<Members>()));

    [Fact]
    public void Create_KeepsNullablePositionalParametersOptional() =>
        Assert.Equal(["name"], Required(SchemaJson.Create<Positional>()));

    [Fact]
    public void Create_AppliesTheRuleToNestedTypes()
    {
        var schema = SchemaJson.Create<Listing>();
        var properties = schema.GetProperty("properties");

        Assert.Equal(["items"], Required(schema));
        Assert.Equal(["name"], Required(properties.GetProperty("items").GetProperty("items")));
        Assert.Equal(["name"], Required(properties.GetProperty("featured")));
    }

    [Fact]
    public void Options_ReadDataThatOmitsANullableRequiredMember()
    {
        var members = JsonSerializer.Deserialize<Members>("""{"title":"T","id":"I"}""", SchemaJson.Options)!;

        Assert.Null(members.Code);
        Assert.Null(members.Subtitle);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Members>("""{"id":"I"}""", SchemaJson.Options));
    }

    [Fact]
    public void Create_HandlesAMemberWithABooleanSchema() =>
        Assert.Equal(["data"], Required(SchemaJson.Create<Raw>()));

    [Fact]
    public void Create_KeepsANullableRequiredMemberNullable() =>
        Assert.Equal(
            """["string","null"]""",
            SchemaJson.Create<Members>().GetProperty("properties").GetProperty("code").GetProperty("type").GetRawText());
}
