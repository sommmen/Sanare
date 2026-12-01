using System.Globalization;
using Sanare.Core.Runtime;

namespace Sanare.Core.Pagination.Dedupe;

/// <summary>Reads the plan's <c>itemKey</c> pointer out of an extracted item.</summary>
public static class ItemKeyExtractor
{
    public static string? TryGetKey(ExtractionOutcome outcome, string? itemKey)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (string.IsNullOrWhiteSpace(itemKey))
        {
            return null;
        }

        var pointer = itemKey.Trim();
        if (pointer.StartsWith('$'))
        {
            // A JSON-path style key ("$.products[*].sku") names the item property by its last segment.
            pointer = "/" + pointer.TrimStart('$', '.').Replace("[*]", "/*", StringComparison.Ordinal).Replace('.', '/').Trim('/');
        }

        if (!pointer.StartsWith('/'))
        {
            pointer = "/" + pointer;
        }

        if (!outcome.Values.TryGetValue(pointer, out var value) && pointer.Contains("/*/", StringComparison.Ordinal))
        {
            // Item values are keyed relative to the collection, so a collection-qualified pointer is trimmed to its item part.
            outcome.Values.TryGetValue(pointer[(pointer.LastIndexOf("/*/", StringComparison.Ordinal) + 2)..], out value);
        }

        if (value is null && itemKey.TrimStart().StartsWith('$'))
        {
            outcome.Values.TryGetValue("/" + pointer[(pointer.LastIndexOf('/') + 1)..], out value);
        }

        var text = (value switch
        {
            null => null,
            System.Text.Json.JsonElement element when element.ValueKind is System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined => null,
            System.Text.Json.JsonElement element when element.ValueKind == System.Text.Json.JsonValueKind.String => element.GetString(),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString(),
        })?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }
}



