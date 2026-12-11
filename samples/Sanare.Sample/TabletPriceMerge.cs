using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sanare.Sample;

/// <summary>The tablet specs with the shop's price filled in, and which shop variant that price belongs to.</summary>
internal sealed record PricedTablet(JsonElement Data, decimal? Price, string? Variant);

/// <summary>
/// Joins two partial extraction results of one tablet: the specs of its product page, which states no price, and the
/// price of the shop that sells it. Each comes from its own scripted extraction.
/// </summary>
internal static class TabletPriceMerge
{
    /// <summary>Returns the specs schema without its <c>price</c> property, for a product page that states none.</summary>
    public static JsonElement WithoutPrice(JsonElement specsSchema)
    {
        var schema = JsonNode.Parse(specsSchema.GetRawText())!.AsObject();
        schema["properties"]?.AsObject().Remove("price");
        return JsonSerializer.SerializeToElement(schema);
    }

    /// <summary>
    /// Fills the gaps of <paramref name="specs"/> from <paramref name="shop"/>. A spec value the product page filled always
    /// wins; the shop's <c>price</c> fills the price, and its <c>variant</c> is reported rather than merged.
    /// </summary>
    public static PricedTablet Merge(JsonElement specs, JsonElement shop)
    {
        var merged = JsonNode.Parse(specs.GetRawText())?.AsObject() ?? [];
        var shopFields = JsonNode.Parse(shop.GetRawText())?.AsObject() ?? [];
        var variant = shopFields["variant"] is JsonValue text && text.TryGetValue<string>(out var name) && !string.IsNullOrWhiteSpace(name)
            ? name.Trim()
            : null;
        shopFields.Remove("variant");

        Fill(merged, shopFields);
        merged.TryAdd("price", null);

        var price = merged["price"] is JsonValue number && number.TryGetValue<decimal>(out var amount) ? amount : (decimal?)null;
        return new PricedTablet(JsonSerializer.SerializeToElement(merged), price, price is null ? null : variant);
    }

    private static void Fill(JsonObject target, JsonObject source)
    {
        foreach (var (key, value) in source.ToArray())
        {
            if (!IsFilled(value))
            {
                continue;
            }

            if (target[key] is JsonObject existing && value is JsonObject nested)
            {
                Fill(existing, nested);
            }
            else if (!IsFilled(target[key]))
            {
                target[key] = value!.DeepClone();
            }
        }
    }

    private static bool IsFilled(JsonNode? node) => node switch
    {
        null => false,
        JsonArray array => array.Any(IsFilled),
        JsonObject obj => obj.Any(property => IsFilled(property.Value)),
        JsonValue value when value.TryGetValue<string>(out var text) => !string.IsNullOrWhiteSpace(text),
        _ => true,
    };
}
