using System.Text.Json;

namespace Sanare.Core.Extraction;

/// <summary>
/// Checks extracted JSON against the subset of JSON Schema that extraction schemas use: <c>type</c> (single or a list
/// that may include <c>null</c>), <c>properties</c>, <c>required</c>, <c>items</c> and <c>enum</c>.
/// </summary>
internal static class JsonSchemaChecker
{
    /// <summary>Returns the problems found, empty when <paramref name="value"/> matches <paramref name="schema"/>.</summary>
    public static IReadOnlyList<string> Check(JsonElement value, JsonElement schema)
    {
        var problems = new List<string>();
        Check(value, schema, "$", problems);
        return problems;
    }

    /// <summary>Returns <see langword="true"/> when no leaf value in <paramref name="value"/> carries data.</summary>
    /// <remarks>
    /// A script that still runs but finds nothing has usually lost its selectors. Booleans do not count as data when
    /// other values exist, because scripts typically derive them from an element's absence, which a redesign also causes.
    /// Empty arrays are not data either, but they are not non-boolean leaves, so they never turn a result with
    /// a <see langword="true"/> boolean into an empty one. A result of only <see langword="false"/> booleans is empty.
    /// </remarks>
    public static bool IsEmpty(JsonElement value) =>
        !FilledPaths(value).Any() && (HasNonBooleanLeaf(value) || !HasLeaf(value, JsonValueKind.True));

    /// <summary>Returns the paths of the non-boolean leaves in <paramref name="value"/> that carry data.</summary>
    public static IEnumerable<string> FilledPaths(JsonElement value, string path = "$") => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().SelectMany(property => FilledPaths(property.Value, $"{path}.{property.Name}")),
        JsonValueKind.Array => value.EnumerateArray().Any(item => FilledPaths(item).Any()) ? [path] : [],
        JsonValueKind.String => string.IsNullOrWhiteSpace(value.GetString()) ? [] : [path],
        JsonValueKind.Number => [path],
        _ => [],
    };

    private static bool HasNonBooleanLeaf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().Any(property => HasNonBooleanLeaf(property.Value)),
        JsonValueKind.Array => value.EnumerateArray().Any(HasNonBooleanLeaf),
        JsonValueKind.True or JsonValueKind.False => false,
        _ => true,
    };

    private static bool HasLeaf(JsonElement value, JsonValueKind kind) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().Any(property => HasLeaf(property.Value, kind)),
        JsonValueKind.Array => value.EnumerateArray().Any(item => HasLeaf(item, kind)),
        _ => value.ValueKind == kind,
    };

    private static void Check(JsonElement value, JsonElement schema, string path, List<string> problems)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (schema.TryGetProperty("type", out var type) && !MatchesType(value, type))
        {
            problems.Add($"{path} should be {type.GetRawText()} but is {Describe(value)}.");
            return;
        }

        if (schema.TryGetProperty("enum", out var allowed) && allowed.ValueKind == JsonValueKind.Array
            && value.ValueKind != JsonValueKind.Null
            && !allowed.EnumerateArray().Any(option => JsonElement.DeepEquals(option, value)))
        {
            problems.Add($"{path} should be one of {allowed.GetRawText()}.");
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            CheckObject(value, schema, path, problems);
        }
        else if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items))
        {
            var index = 0;
            foreach (var item in value.EnumerateArray())
            {
                Check(item, items, $"{path}[{index++}]", problems);
            }
        }
    }

    private static void CheckObject(JsonElement value, JsonElement schema, string path, List<string> problems)
    {
        if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
        {
            foreach (var name in required.EnumerateArray().Select(name => name.GetString()).OfType<string>())
            {
                if (!value.TryGetProperty(name, out _))
                {
                    problems.Add($"{path}.{name} is required.");
                }
            }
        }

        if (schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in properties.EnumerateObject())
            {
                if (value.TryGetProperty(property.Name, out var child))
                {
                    Check(child, property.Value, $"{path}.{property.Name}", problems);
                }
            }
        }
    }

    private static bool MatchesType(JsonElement value, JsonElement type) => type.ValueKind switch
    {
        JsonValueKind.String => MatchesType(value, type.GetString()),
        JsonValueKind.Array => type.EnumerateArray()
            .Any(option => MatchesType(value, option.ValueKind == JsonValueKind.String ? option.GetString() : null)),
        _ => true,
    };

    private static bool MatchesType(JsonElement value, string? type) => type switch
    {
        "null" => value.ValueKind == JsonValueKind.Null,
        "string" => value.ValueKind == JsonValueKind.String,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "number" => value.ValueKind == JsonValueKind.Number,
        "integer" => value.ValueKind == JsonValueKind.Number && IsWholeNumber(value),
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        _ => true,
    };

    private static bool IsWholeNumber(JsonElement value) =>
        value.TryGetInt64(out _)
        || (value.TryGetDouble(out var number) && double.IsInteger(number));

    private static string Describe(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => "null",
        JsonValueKind.True or JsonValueKind.False => "a boolean",
        JsonValueKind.Number => $"the number {value.GetRawText()}",
        JsonValueKind.String => $"the string {value.GetRawText()}",
        JsonValueKind.Array => "an array",
        _ => "an object",
    };
}
