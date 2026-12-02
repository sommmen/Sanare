using System.Text.Json;

namespace Sanare.Sample;

/// <summary>Compares extracted data with a hand-checked expected result, leaf by leaf.</summary>
internal static class ExpectedComparison
{
    /// <summary>Returns every expected leaf path with whether the extracted value matches it.</summary>
    public static IReadOnlyList<(string Path, bool Matches, string Expected, string Actual)> Compare(JsonElement expected, JsonElement actual)
    {
        var results = new List<(string, bool, string, string)>();
        Walk(expected, actual, "$", results);
        return results;
    }

    private static void Walk(JsonElement expected, JsonElement actual, string path, List<(string, bool, string, string)> results)
    {
        if (expected.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in expected.EnumerateObject())
            {
                var child = actual.ValueKind == JsonValueKind.Object && actual.TryGetProperty(property.Name, out var value)
                    ? value
                    : default;
                Walk(property.Value, child, $"{path}.{property.Name}", results);
            }

            return;
        }

        results.Add((path, Matches(expected, actual), expected.GetRawText(), actual.ValueKind == JsonValueKind.Undefined ? "missing" : actual.GetRawText()));
    }

    private static bool Matches(JsonElement expected, JsonElement actual) => expected.ValueKind switch
    {
        JsonValueKind.Number => actual.ValueKind == JsonValueKind.Number && Math.Abs(expected.GetDouble() - actual.GetDouble()) < 0.001,
        JsonValueKind.String => actual.ValueKind == JsonValueKind.String && Normalize(expected.GetString()) == Normalize(actual.GetString()),
        JsonValueKind.Array => actual.ValueKind == JsonValueKind.Array
            && expected.GetArrayLength() == actual.GetArrayLength()
            && expected.EnumerateArray().Zip(actual.EnumerateArray()).All(pair => Matches(pair.First, pair.Second)),
        _ => actual.ValueKind != JsonValueKind.Undefined && JsonElement.DeepEquals(expected, actual),
    };

    // Pages mix non-breaking and regular spaces and curly and straight quotes; those differences are not extraction errors.
    private static string Normalize(string? text) =>
        string.Join(' ', (text ?? "").Replace('\u00A0', ' ').Replace('’', '\'').Split(' ', StringSplitOptions.RemoveEmptyEntries));
}
