using System.Text.Json;

namespace Sanare.Core.Scripting;

/// <summary>Compares a draft script's output with a fixture's baseline field by field.</summary>
internal static class FixtureDiff
{
    private const int MaxValueLength = 60;

    /// <summary>Lists every difference between <paramref name="baseline"/> and <paramref name="draft"/> as a JSON pointer and what changed there; empty when they are equal.</summary>
    public static IReadOnlyList<string> Compare(JsonElement baseline, JsonElement draft)
    {
        var differences = new List<string>();
        Walk(baseline, draft, "", differences);
        return differences;
    }

    private static void Walk(JsonElement baseline, JsonElement draft, string path, List<string> differences)
    {
        var at = path.Length == 0 ? "(root)" : path;
        if (baseline.ValueKind == JsonValueKind.Object && draft.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in baseline.EnumerateObject())
            {
                var child = $"{path}/{Escape(property.Name)}";
                if (draft.TryGetProperty(property.Name, out var other))
                {
                    Walk(property.Value, other, child, differences);
                }
                else
                {
                    differences.Add($"{child}: missing in the draft (baseline {Show(property.Value)})");
                }
            }

            differences.AddRange(draft.EnumerateObject()
                .Where(property => !baseline.TryGetProperty(property.Name, out _))
                .Select(property => $"{path}/{Escape(property.Name)}: not in the baseline (draft {Show(property.Value)})"));
            return;
        }

        if (baseline.ValueKind == JsonValueKind.Array && draft.ValueKind == JsonValueKind.Array)
        {
            var (expected, actual) = (baseline.GetArrayLength(), draft.GetArrayLength());
            if (expected != actual)
            {
                differences.Add($"{at}: {expected} items in the baseline, {actual} in the draft");
            }

            for (var index = 0; index < Math.Min(expected, actual); index++)
            {
                Walk(baseline[index], draft[index], $"{path}/{index}", differences);
            }

            return;
        }

        var (was, now) = (Kind(baseline), Kind(draft));
        if (was != now)
        {
            differences.Add(now == "null"
                ? $"{at}: became null (baseline {Show(baseline)})"
                : was == "null"
                    ? $"{at}: was null in the baseline, draft {Show(draft)}"
                    : $"{at}: type changed from {was} to {now} (baseline {Show(baseline)}, draft {Show(draft)})");
        }
        else if (!Equal(baseline, draft))
        {
            differences.Add($"{at}: baseline {Show(baseline)}, draft {Show(draft)}");
        }
    }

    private static bool Equal(JsonElement left, JsonElement right) =>
        left.ValueKind == JsonValueKind.Number && left.TryGetDecimal(out var a) && right.TryGetDecimal(out var b)
            ? a == b
            : JsonElement.DeepEquals(left, right);

    private static string Kind(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Undefined => "null",
        _ => value.ValueKind.ToString().ToLowerInvariant(),
    };

    private static string Show(JsonElement value)
    {
        var text = value.GetRawText();
        return text.Length <= MaxValueLength ? text : text[..(char.IsHighSurrogate(text[MaxValueLength - 1]) ? MaxValueLength - 1 : MaxValueLength)] + "...";
    }

    private static string Escape(string name) => name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
}
