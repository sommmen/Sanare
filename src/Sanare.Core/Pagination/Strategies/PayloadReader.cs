using System.Text.Json;

namespace Sanare.Core.Pagination.Strategies;

internal static class PayloadReader
{
    public static bool LooksLikeJson(string body)
    {
        var trimmed = body.AsSpan().TrimStart();
        return trimmed.Length > 0 && trimmed[0] is '{' or '[';
    }

    /// <summary>Reads a scalar at an RFC 6901 pointer; null when the payload is not JSON, the pointer misses, or the value is null/empty.</summary>
    private static bool HasInvalidEscape(string pointer)
    {
        for (var index = 0; index < pointer.Length; index++)
        {
            if (pointer[index] == '~' && (++index >= pointer.Length || pointer[index] is not ('0' or '1'))) return true;
        }
        return false;
    }

    public static string? ReadScalar(string body, string pointer)
    {
        if (!LooksLikeJson(body))
        {
            return null;
        }

        if (pointer.Length > 0 && !pointer.StartsWith('/') || HasInvalidEscape(pointer))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var current = document.RootElement;
            foreach (var raw in pointer.Split('/').Skip(1))
            {
                var segment = raw.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
                if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(segment, out var property))
                {
                    current = property;
                }
                else if (current.ValueKind == JsonValueKind.Array && int.TryParse(segment, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index) && index >= 0 && index < current.GetArrayLength())
                {
                    current = current[index];
                }
                else
                {
                    return null;
                }
            }

            return current.ValueKind switch
            {
                JsonValueKind.String => current.GetString(),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => current.GetRawText(),
                _ => null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }
}


