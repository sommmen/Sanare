using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sanare.Core.Extraction;

/// <summary>
/// Checks extracted JSON against the subset of JSON Schema that extraction schemas use: <c>type</c> (single or a list
/// that may include <c>null</c>), <c>properties</c>, <c>required</c>, <c>additionalProperties</c>, <c>items</c>,
/// <c>enum</c>, <c>oneOf</c>, <c>anyOf</c>, document-local <c>$ref</c>, <c>format</c> (<c>uri</c>, <c>uri-reference</c>,
/// <c>date</c> and <c>date-time</c>), <c>pattern</c> and the numeric bounds <c>minimum</c>, <c>maximum</c>,
/// <c>exclusiveMinimum</c> and <c>exclusiveMaximum</c>. Other keywords and unknown formats are ignored.
/// <see cref="Check(JsonElement, JsonElement)"/> reports a missing required key; <see cref="EmptyRequired(JsonElement, JsonElement, IReadOnlyCollection{string})"/> reports a
/// required value that is present but empty, a stricter meaning of <c>required</c> than JSON Schema's.
/// </summary>
internal static partial class JsonSchemaChecker
{
    private const int MaxExactExponentGap = 4096;

    private static readonly TimeSpan PatternTimeout = TimeSpan.FromSeconds(1);

    private static readonly string[] DateTimeFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ssK",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
    ];

    [GeneratedRegex(@"(?<=\.\d{7})\d+")]
    private static partial Regex ExtraFractionDigits();

    /// <summary>Returns the problems found, empty when <paramref name="value"/> matches <paramref name="schema"/>.</summary>
    public static IReadOnlyList<string> Check(JsonElement value, JsonElement schema)
    {
        var problems = new List<string>();
        Check(value, schema, schema, "$", problems, []);
        return problems;
    }

    /// <summary>
    /// Returns the paths of properties listed in a <c>required</c> keyword whose value is present but empty: <c>null</c>,
    /// a blank string or an array without a filled item. Numbers, booleans and objects count as filled when not
    /// <c>null</c>. Run it on a value that passes <see cref="Check(JsonElement, JsonElement)"/>; absent keys are its concern.
    /// </summary>
    /// <param name="value">The extracted data.</param>
    /// <param name="schema">The schema the data matches.</param>
    /// <param name="exemptPaths">Paths never reported, such as a listing's next-page link that is empty on the last page.</param>
    /// <remarks>
    /// Plain JSON Schema accepts <c>null</c> for a required nullable property. Extraction schemas keep every field nullable,
    /// so <c>required</c> deliberately means "present and filled" here; otherwise it could not express a field a record is
    /// useless without.
    /// </remarks>
    public static IReadOnlyList<string> EmptyRequired(JsonElement value, JsonElement schema, IReadOnlyCollection<string>? exemptPaths = null)
    {
        var empty = new List<string>();
        EmptyRequired(value, schema, schema, "$", empty, []);
        return exemptPaths is { Count: > 0 } ? [.. empty.Where(path => !exemptPaths.Contains(path))] : empty;
    }

    private static void EmptyRequired(JsonElement value, JsonElement schema, JsonElement root, string path, List<string> empty, ImmutableHashSet<string> followed)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (schema.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String
            && reference.GetString() is { } target && (target == "#" || target.StartsWith("#/", StringComparison.Ordinal))
            && !followed.Contains(target) && TryResolve(root, target, out var resolved))
        {
            EmptyRequired(value, resolved, root, path, empty, followed.Add(target));
        }

        foreach (var keyword in (string[])["anyOf", "oneOf"])
        {
            if (schema.TryGetProperty(keyword, out var alternatives) && alternatives.ValueKind == JsonValueKind.Array)
            {
                EmptyRequiredInAlternatives(value, alternatives, root, path, empty, followed);
            }
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                EmptyRequiredInObject(value, schema, root, path, empty);
                break;
            case JsonValueKind.Array when schema.TryGetProperty("items", out var items):
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    EmptyRequired(item, items, root, $"{path}[{index++}]", empty, []);
                }

                break;
        }
    }

    // Only alternatives the value structurally matches apply; when any of them is satisfied, the value is.
    private static void EmptyRequiredInAlternatives(
        JsonElement value, JsonElement alternatives, JsonElement root, string path, List<string> empty, ImmutableHashSet<string> followed)
    {
        List<string>? first = null;
        foreach (var alternative in alternatives.EnumerateArray())
        {
            var problems = new List<string>();
            Check(value, alternative, root, path, problems, followed);
            if (problems.Count > 0)
            {
                continue;
            }

            var branch = new List<string>();
            EmptyRequired(value, alternative, root, path, branch, followed);
            if (branch.Count == 0)
            {
                return;
            }

            first ??= branch;
        }

        if (first is not null)
        {
            empty.AddRange(first);
        }
    }

    private static void EmptyRequiredInObject(JsonElement value, JsonElement schema, JsonElement root, string path, List<string> empty)
    {
        if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
        {
            foreach (var name in required.EnumerateArray().Select(name => name.GetString()).OfType<string>())
            {
                if (value.TryGetProperty(name, out var child) && !IsFilled(child))
                {
                    empty.Add($"{path}.{name}");
                }
            }
        }

        var hasProperties = schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object;
        var additional = schema.TryGetProperty("additionalProperties", out var additionalSchema) && additionalSchema.ValueKind == JsonValueKind.Object;
        foreach (var property in value.EnumerateObject())
        {
            if (hasProperties && properties.TryGetProperty(property.Name, out var propertySchema))
            {
                EmptyRequired(property.Value, propertySchema, root, $"{path}.{property.Name}", empty, []);
            }
            else if (additional)
            {
                EmptyRequired(property.Value, additionalSchema, root, $"{path}.{property.Name}", empty, []);
            }
        }
    }

    private static bool IsFilled(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => false,
        JsonValueKind.String => !string.IsNullOrWhiteSpace(value.GetString()),
        JsonValueKind.Array => value.EnumerateArray().Any(IsFilled),
        _ => true,
    };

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

    private static void Check(JsonElement value, JsonElement schema, JsonElement root, string path, List<string> problems, ImmutableHashSet<string> followed)
    {
        if (schema.ValueKind == JsonValueKind.False)
        {
            problems.Add($"{path} is not allowed by the schema.");
            return;
        }

        if (schema.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (schema.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String)
        {
            CheckReference(value, reference.GetString()!, root, path, problems, followed);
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

        CheckAlternatives(value, schema, root, path, problems, followed);

        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                CheckObject(value, schema, root, path, problems);
                break;
            case JsonValueKind.Array when schema.TryGetProperty("items", out var items):
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    Check(item, items, root, $"{path}[{index++}]", problems, []);
                }

                break;
            case JsonValueKind.String:
                CheckString(value, schema, path, problems);
                break;
            case JsonValueKind.Number:
                CheckNumber(value, schema, path, problems);
                break;
        }
    }

    private static void CheckReference(JsonElement value, string reference, JsonElement root, string path, List<string> problems, ImmutableHashSet<string> followed)
    {
        if (reference != "#" && !reference.StartsWith("#/", StringComparison.Ordinal))
        {
            return;
        }

        if (followed.Contains(reference) || !TryResolve(root, reference, out var target))
        {
            return;
        }

        Check(value, target, root, path, problems, followed.Add(reference));
    }

    private static bool TryResolve(JsonElement root, string reference, out JsonElement target)
    {
        target = root;
        if (reference == "#")
        {
            return true;
        }

        foreach (var segment in reference[2..].Split('/'))
        {
            var name = Uri.UnescapeDataString(segment).Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (target.ValueKind == JsonValueKind.Object && target.TryGetProperty(name, out var child))
            {
                target = child;
            }
            else if (target.ValueKind == JsonValueKind.Array
                && int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                && index < target.GetArrayLength())
            {
                target = target[index];
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    private static void CheckAlternatives(JsonElement value, JsonElement schema, JsonElement root, string path, List<string> problems, ImmutableHashSet<string> followed)
    {
        if (schema.TryGetProperty("anyOf", out var anyOf) && anyOf.ValueKind == JsonValueKind.Array && anyOf.GetArrayLength() > 0)
        {
            var failures = new List<string>();
            if (CountMatches(value, anyOf, root, path, failures, followed, stopAtFirst: true) == 0)
            {
                problems.Add($"{path} should match at least one of the anyOf schemas: {string.Join(" ", failures)}");
            }
        }

        if (schema.TryGetProperty("oneOf", out var oneOf) && oneOf.ValueKind == JsonValueKind.Array && oneOf.GetArrayLength() > 0)
        {
            var failures = new List<string>();
            var matching = CountMatches(value, oneOf, root, path, failures, followed, stopAtFirst: false);
            if (matching == 0)
            {
                problems.Add($"{path} should match exactly one of the oneOf schemas, but matches none: {string.Join(" ", failures)}");
            }
            else if (matching > 1)
            {
                problems.Add($"{path} should match exactly one of the oneOf schemas, but matches {matching}.");
            }
        }
    }

    private static int CountMatches(
        JsonElement value, JsonElement alternatives, JsonElement root, string path, List<string> failures, ImmutableHashSet<string> followed, bool stopAtFirst)
    {
        var matching = 0;
        foreach (var alternative in alternatives.EnumerateArray())
        {
            var branch = new List<string>();
            Check(value, alternative, root, path, branch, followed);
            if (branch.Count == 0)
            {
                matching++;
                if (stopAtFirst)
                {
                    break;
                }
            }
            else
            {
                failures.Add($"[{string.Join(" ", branch)}]");
            }
        }

        return matching;
    }

    private static void CheckObject(JsonElement value, JsonElement schema, JsonElement root, string path, List<string> problems)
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

        var hasProperties = schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object;
        if (hasProperties)
        {
            foreach (var property in properties.EnumerateObject())
            {
                if (value.TryGetProperty(property.Name, out var child))
                {
                    Check(child, property.Value, root, $"{path}.{property.Name}", problems, []);
                }
            }
        }

        if (!schema.TryGetProperty("additionalProperties", out var additional))
        {
            return;
        }

        foreach (var property in value.EnumerateObject())
        {
            if (hasProperties && properties.TryGetProperty(property.Name, out _))
            {
                continue;
            }

            if (additional.ValueKind == JsonValueKind.False)
            {
                problems.Add($"{path}.{property.Name} is not allowed by the schema.");
            }
            else if (additional.ValueKind == JsonValueKind.Object)
            {
                Check(property.Value, additional, root, $"{path}.{property.Name}", problems, []);
            }
        }
    }

    private static void CheckString(JsonElement value, JsonElement schema, string path, List<string> problems)
    {
        var text = value.GetString() ?? string.Empty;

        if (schema.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.String
            && !MatchesFormat(text, format.GetString()))
        {
            problems.Add($"{path} should be a valid {format.GetString()} but is {value.GetRawText()}.");
        }

        if (!schema.TryGetProperty("pattern", out var pattern) || pattern.ValueKind != JsonValueKind.String)
        {
            return;
        }

        try
        {
            if (!Regex.IsMatch(text, pattern.GetString()!, RegexOptions.CultureInvariant, PatternTimeout))
            {
                problems.Add($"{path} should match the pattern {pattern.GetRawText()} but is {value.GetRawText()}.");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
        {
        }
    }

    private static void CheckNumber(JsonElement value, JsonElement schema, string path, List<string> problems)
    {
        if (Bound(schema, "minimum") is { } minimum && Compare(value, minimum) < 0)
        {
            problems.Add($"{path} should be at least {minimum.GetRawText()} but is {value.GetRawText()}.");
        }

        if (Bound(schema, "exclusiveMinimum") is { } exclusiveMinimum && Compare(value, exclusiveMinimum) <= 0)
        {
            problems.Add($"{path} should be greater than {exclusiveMinimum.GetRawText()} but is {value.GetRawText()}.");
        }

        if (Bound(schema, "maximum") is { } maximum && Compare(value, maximum) > 0)
        {
            problems.Add($"{path} should be at most {maximum.GetRawText()} but is {value.GetRawText()}.");
        }

        if (Bound(schema, "exclusiveMaximum") is { } exclusiveMaximum && Compare(value, exclusiveMaximum) >= 0)
        {
            problems.Add($"{path} should be less than {exclusiveMaximum.GetRawText()} but is {value.GetRawText()}.");
        }
    }

    private static JsonElement? Bound(JsonElement schema, string keyword) =>
        schema.TryGetProperty(keyword, out var bound) && bound.ValueKind == JsonValueKind.Number ? bound : null;

    private static int Compare(JsonElement value, JsonElement bound)
    {
        if (TryCompareExactly(value.GetRawText(), bound.GetRawText(), out var order))
        {
            return order;
        }

        return value.TryGetDouble(out var number) && bound.TryGetDouble(out var limit) ? number.CompareTo(limit) : 0;
    }

    private static bool TryCompareExactly(string left, string right, out int order)
    {
        order = 0;
        if (!TryParseDecimalNumber(left, out var leftMantissa, out var leftExponent)
            || !TryParseDecimalNumber(right, out var rightMantissa, out var rightExponent)
            || Math.Abs((long)leftExponent - rightExponent) > MaxExactExponentGap)
        {
            return false;
        }

        var exponent = Math.Min(leftExponent, rightExponent);
        order = (leftMantissa * BigInteger.Pow(10, leftExponent - exponent)).CompareTo(rightMantissa * BigInteger.Pow(10, rightExponent - exponent));
        return true;
    }

    private static bool TryParseDecimalNumber(string raw, out BigInteger mantissa, out int exponent)
    {
        mantissa = default;
        exponent = 0;
        var exponentStart = raw.IndexOfAny(['e', 'E']);
        var significand = exponentStart < 0 ? raw : raw[..exponentStart];
        if (exponentStart >= 0 && !int.TryParse(raw[(exponentStart + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
        {
            return false;
        }

        var point = significand.IndexOf('.', StringComparison.Ordinal);
        if (point >= 0)
        {
            exponent -= significand.Length - point - 1;
            significand = significand.Remove(point, 1);
        }

        return BigInteger.TryParse(significand, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out mantissa);
    }
    private static bool MatchesFormat(string text, string? format) => format switch
    {
        "uri" => UriWithScheme().IsMatch(text) && Uri.TryCreate(text, UriKind.Absolute, out _),
        "uri-reference" => !text.Any(char.IsWhiteSpace) && Uri.TryCreate(text, UriKind.RelativeOrAbsolute, out _),
        "date" => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
        "date-time" => DateTimeOffset.TryParseExact(ExtraFractionDigits().Replace(text, string.Empty), DateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
        _ => true,
    };

    // Requires a scheme of two or more characters so a Windows path such as C:\temp is not taken for a URI.
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.\-]+:\S*$", RegexOptions.CultureInvariant)]
    private static partial Regex UriWithScheme();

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
