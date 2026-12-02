using System.Text.Json;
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
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };

        // Schema generation needs read-only options; freezing them up front avoids a race with first use elsewhere.
        options.MakeReadOnly();
        return options;
    }

    /// <summary>Creates the JSON Schema of <typeparamref name="T"/> as the agent and the checker see it.</summary>
    public static JsonElement Create<T>() => AIJsonUtilities.CreateJsonSchema(typeof(T), serializerOptions: Options);

    /// <summary>Parses a JSON Schema document, for example one loaded from a file for an arbitrary page.</summary>
    public static JsonElement Parse(string schemaJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaJson);
        using var document = JsonDocument.Parse(schemaJson);
        return document.RootElement.Clone();
    }
}
