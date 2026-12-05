using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;

namespace Sanare.Core.Extraction;

/// <summary>JSON settings and JSON Schema generation shared by every extraction path.</summary>
public static class SchemaJson
{
    /// <summary>Gets the serializer options results are read with: camelCase, numbers accepted as strings.</summary>
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
            Converters = { new JsonStringEnumConverter() },
            TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { MakeNullableMembersOptional } },
        };

        // Schema generation needs read-only options; freezing them up front avoids a race with first use elsewhere.
        options.MakeReadOnly();
        return options;
    }

    // Create<T>() leaves nullable members out of "required", so a script may omit them; reading must accept that too.
    private static void MakeNullableMembersOptional(JsonTypeInfo type)
    {
        if (type.Kind != JsonTypeInfoKind.Object)
        {
            return;
        }

        foreach (var property in type.Properties.Where(property => property.IsRequired && property.IsSetNullable))
        {
            property.IsRequired = false;
        }
    }

    /// <summary>Creates the JSON Schema of <typeparamref name="T"/> as the agent and the checker see it.</summary>
    /// <remarks>
    /// A non-nullable <c>required</c> member, <see cref="JsonRequiredAttribute"/> member or positional record parameter
    /// without a default is listed in <c>required</c>, which the checker reads as "present and filled". A nullable member is
    /// never listed, whichever of those it is, so nullability alone says a field may be empty. To require a nullable field,
    /// use a schema file.
    /// </remarks>
    public static JsonElement Create<T>()
    {
        var schema = JsonNode.Parse(AIJsonUtilities.CreateJsonSchema(typeof(T), serializerOptions: Options).GetRawText())!;
        var nullable = new List<(JsonArray Required, JsonNode? Name)>();
        FindNullableRequired(schema, schema, nullable);
        foreach (var (required, name) in nullable)
        {
            required.Remove(name);
            if (required.Count == 0)
            {
                required.Parent?.AsObject().Remove("required");
            }
        }

        return JsonSerializer.SerializeToElement(schema);
    }

    // Collected before removing so a $ref into a schema whose required list changes still sees the original types.
    private static void FindNullableRequired(JsonNode? node, JsonNode root, List<(JsonArray, JsonNode?)> nullable)
    {
        switch (node)
        {
            case JsonObject schema:
                if (schema["required"] is JsonArray required && schema["properties"] is JsonObject properties)
                {
                    nullable.AddRange(required
                        .Where(name => name?.GetValueKind() == JsonValueKind.String && IsNullable(properties[name.GetValue<string>()], root))
                        .Select(name => (required, name)));
                }

                foreach (var (_, child) in schema)
                {
                    FindNullableRequired(child, root, nullable);
                }

                break;
            case JsonArray items:
                foreach (var item in items)
                {
                    FindNullableRequired(item, root, nullable);
                }

                break;
        }
    }

    // A JsonElement, JsonNode or object member is the boolean schema `true`, which says nothing about nullability.
    private static bool IsNullable(JsonNode? property, JsonNode root, int depth = 0) => property is JsonObject schema && schema["type"] switch
    {
        JsonArray types => types.Any(type => type?.GetValueKind() == JsonValueKind.String && type.GetValue<string>() == "null"),
        JsonValue type => type.GetValueKind() == JsonValueKind.String && type.GetValue<string>() == "null",
        null when depth < 32 && schema["$ref"] is JsonValue reference && reference.GetValueKind() == JsonValueKind.String
            && Resolve(root, reference.GetValue<string>()) is { } target => IsNullable(target, root, depth + 1),
        _ => false,
    };

    private static JsonNode? Resolve(JsonNode root, string reference)
    {
        if (!reference.StartsWith("#/", StringComparison.Ordinal))
        {
            return null;
        }

        var target = root;
        foreach (var segment in reference[2..].Split('/'))
        {
            var name = segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            target = target switch
            {
                JsonObject obj => obj[name],
                JsonArray array when int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < array.Count => array[index],
                _ => null,
            };
            if (target is null)
            {
                return null;
            }
        }

        return target;
    }

    /// <summary>Parses a JSON Schema document, for example one loaded from a file for an arbitrary page.</summary>
    public static JsonElement Parse(string schemaJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaJson);
        using var document = JsonDocument.Parse(schemaJson);
        return document.RootElement.Clone();
    }
}
