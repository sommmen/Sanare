using System.Globalization;
using System.Text.Json;

namespace Sanare.Core.Scripting;

/// <summary>
/// The part of <see cref="ScriptInputs"/> that identifies a script: the property names of the values (no scalar types, no array items) and the names of the file inputs.
/// Values, file names, MIME types and bytes never take part, so one script serves every value of the same shape.
/// </summary>
internal static class ScriptInputSignature
{
    /// <summary>Returns the canonical signature JSON, or <see langword="null"/> when <paramref name="inputs"/> is absent or empty.</summary>
    public static string? For(ScriptInputs? inputs)
    {
        if (inputs is null || inputs.IsEmpty)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("files");
            foreach (var name in inputs.Files.Keys.Order(StringComparer.Ordinal))
            {
                writer.WriteStringValue(name);
            }

            writer.WriteEndArray();
            writer.WritePropertyName("values");
            InputSchema(inputs).WriteTo(writer);
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>Returns the explicit input schema in canonical form, or the schema derived from the shape of the values.</summary>
    public static JsonElement InputSchema(ScriptInputs inputs)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            if (inputs.Schema is { } schema)
            {
                WriteCanonical(writer, schema);
            }
            else
            {
                WriteShape(writer, inputs.Values);
            }
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    /// <summary>Returns the signature as a JSON element, for the script's metadata.</summary>
    public static JsonElement? Describe(ScriptInputs? inputs)
    {
        if (For(inputs) is not { } signature)
        {
            return null;
        }

        using var document = JsonDocument.Parse(signature);
        return document.RootElement.Clone();
    }

    /// <summary>
    /// Returns another valid set of values for the second authoring sample: the next enum value, a number moved by one inside its
    /// bounds, a negated boolean; strings and anything the schema does not describe stay as they are.
    /// </summary>
    public static JsonElement Derive(JsonElement values, JsonElement schema)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteDerived(writer, values, schema);
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    private static void WriteDerived(Utf8JsonWriter writer, JsonElement value, JsonElement schema)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    var propertySchema = schema.ValueKind == JsonValueKind.Object
                        && schema.TryGetProperty("properties", out var properties)
                        && properties.ValueKind == JsonValueKind.Object
                        && properties.TryGetProperty(property.Name, out var found)
                            ? found
                            : default;
                    WriteDerived(writer, property.Value, propertySchema);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.True or JsonValueKind.False:
                writer.WriteBooleanValue(value.ValueKind == JsonValueKind.False);
                break;
            case JsonValueKind.Number:
                WriteDerivedNumber(writer, value, schema);
                break;
            default:
                if (NextEnumValue(value, schema) is { } next)
                {
                    next.WriteTo(writer);
                }
                else
                {
                    value.WriteTo(writer);
                }

                break;
        }
    }

    private static JsonElement? NextEnumValue(JsonElement value, JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("enum", out var options) || options.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = options.EnumerateArray().ToList();
        if (list.Count == 0)
        {
            return null;
        }

        var index = list.FindIndex(option => JsonElement.DeepEquals(option, value));
        return list[(index + 1) % list.Count];
    }

    private static void WriteDerivedNumber(Utf8JsonWriter writer, JsonElement value, JsonElement schema)
    {
        if (NextEnumValue(value, schema) is { } next)
        {
            next.WriteTo(writer);
            return;
        }

        var current = value.GetDouble();
        var candidate = current + 1;
        if (Above(schema, candidate))
        {
            candidate = current - 1;
        }

        if (Below(schema, candidate))
        {
            candidate = current;
        }

        if (value.TryGetInt64(out var whole) && double.IsInteger(candidate))
        {
            writer.WriteNumberValue(whole + (long)(candidate - current));
        }
        else
        {
            writer.WriteNumberValue(candidate);
        }
    }

    private static bool Above(JsonElement schema, double candidate) =>
        Bound(schema, "maximum") is { } maximum && candidate > maximum
        || Bound(schema, "exclusiveMaximum") is { } exclusiveMaximum && candidate >= exclusiveMaximum;

    private static bool Below(JsonElement schema, double candidate) =>
        Bound(schema, "minimum") is { } minimum && candidate < minimum
        || Bound(schema, "exclusiveMinimum") is { } exclusiveMinimum && candidate <= exclusiveMinimum;

    private static double? Bound(JsonElement schema, string keyword) =>
        schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty(keyword, out var bound) && bound.ValueKind == JsonValueKind.Number
            ? bound.GetDouble()
            : null;

    private static void WriteShape(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                writer.WriteString("type", "object");
                writer.WriteStartObject("properties");
                foreach (var property in value.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteShape(writer, property.Value);
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartObject();
                writer.WriteString("type", "array");
                writer.WriteEndObject();
                break;
            default:
                writer.WriteStartObject();
                writer.WriteEndObject();
                break;
        }
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonical(writer, item);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.Number:
                if (decimal.TryParse(element.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                {
                    // Strip trailing zeros so 1, 1.0 and 1e0 share one canonical spelling.
                    writer.WriteNumberValue(number / 1.000000000000000000000000000000000m);
                }
                else
                {
                    writer.WriteNumberValue(element.GetDouble());
                }

                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}
