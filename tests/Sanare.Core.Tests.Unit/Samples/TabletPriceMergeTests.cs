using System.Text.Json;
using Sanare.Core.Extraction;
using Sanare.Sample;

namespace Sanare.Core.Tests.Unit.Samples;

public class TabletPriceMergeTests
{
    private static JsonElement SpecsSchema => SchemaJson.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Samples", "Schemas", "tablet-specs.schema.json")));

    private static JsonElement ShopSchema => SchemaJson.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Samples", "Schemas", "honor-magicpad-4-shop.schema.json")));

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Merge_FillsThePriceFromTheShopAndNamesTheVariant()
    {
        var specs = Json("""{"name":"Example Pad 4","price":null,"weightGrams":450,"battery":{"capacityMah":10100}}""");
        var shop = Json("""{"price":699.9,"variant":"Grey/Basic 8GB+256GB"}""");

        var merged = TabletPriceMerge.Merge(specs, shop);

        Assert.Equal(699.9m, merged.Price);
        Assert.Equal("Grey/Basic 8GB+256GB", merged.Variant);
        Assert.Equal(699.9m, merged.Data.GetProperty("price").GetDecimal());
        Assert.Equal(450, merged.Data.GetProperty("weightGrams").GetInt32());
        Assert.Equal(10100, merged.Data.GetProperty("battery").GetProperty("capacityMah").GetInt32());
        Assert.False(merged.Data.TryGetProperty("variant", out _));
        Assert.Empty(JsonSchemaChecker.Check(merged.Data, SpecsSchema));
    }

    [Fact]
    public void Merge_FillsThePriceWhenTheSpecsOmitTheProperty()
    {
        var merged = TabletPriceMerge.Merge(Json("""{"name":"Example Pad 4"}"""), Json("""{"price":799,"variant":"Grey"}"""));

        Assert.Equal(799m, merged.Data.GetProperty("price").GetDecimal());
    }

    [Theory]
    [InlineData("""{"price":null,"variant":null}""")]
    [InlineData("""{"variant":"Grey"}""")]
    [InlineData("""{}""")]
    public void Merge_LeavesThePriceNullWhenTheShopStatesNone(string shopJson)
    {
        var merged = TabletPriceMerge.Merge(Json("""{"name":"Example Pad 4","weightGrams":450}"""), Json(shopJson));

        Assert.Null(merged.Price);
        Assert.Null(merged.Variant);
        Assert.Equal(JsonValueKind.Null, merged.Data.GetProperty("price").ValueKind);
        Assert.Equal(450, merged.Data.GetProperty("weightGrams").GetInt32());
        Assert.Empty(JsonSchemaChecker.Check(merged.Data, SpecsSchema));
    }

    [Fact]
    public void Merge_KeepsTheProductPageValueWhenTheShopDisagrees()
    {
        var specs = Json("""{"name":"Example Pad 4","price":649,"weightGrams":450}""");
        var shop = Json("""{"price":699.9,"variant":"Grey","weightGrams":500,"name":"Example Pad 4 Shop Edition"}""");

        var merged = TabletPriceMerge.Merge(specs, shop);

        Assert.Equal("Example Pad 4", merged.Data.GetProperty("name").GetString());
        Assert.Equal(450, merged.Data.GetProperty("weightGrams").GetInt32());
        Assert.Equal(649m, merged.Price);
    }

    [Fact]
    public void WithoutPrice_DropsOnlyThePriceProperty()
    {
        var schema = TabletPriceMerge.WithoutPrice(SpecsSchema);

        Assert.False(schema.GetProperty("properties").TryGetProperty("price", out _));
        Assert.True(schema.GetProperty("properties").TryGetProperty("weightGrams", out _));
        Assert.True(SpecsSchema.GetProperty("properties").TryGetProperty("price", out _));
    }

    [Fact]
    public void ShopSchema_RequiresAPlainNumberPriceAndTheVariant()
    {
        Assert.Empty(JsonSchemaChecker.Check(Json("""{"price":699.9,"variant":"Grey"}"""), ShopSchema));
        Assert.NotEmpty(JsonSchemaChecker.Check(Json("""{"price":null,"variant":"Grey"}"""), ShopSchema));
        Assert.NotEmpty(JsonSchemaChecker.Check(Json("""{"price":"€ 699,90","variant":"Grey"}"""), ShopSchema));
        Assert.NotEmpty(JsonSchemaChecker.Check(Json("""{"price":699.9}"""), ShopSchema));
    }
}
