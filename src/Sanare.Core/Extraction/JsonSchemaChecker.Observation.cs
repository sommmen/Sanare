using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Sanare.Core.Extraction;

internal static partial class JsonSchemaChecker
{
    /// <summary>Observes every leaf path of <paramref name="value"/> once, folding list items into one path with a <c>[]</c> segment.</summary>
    /// <remarks>
    /// A scalar, <c>null</c>, empty object or list is a leaf at its own path; a list is also observed at its own path.
    /// An item that lacks a key its siblings have counts as an unfilled value at that path. Filled follows
    /// <see cref="FilledPaths(JsonElement, string)"/>, so booleans never count as filled. Cost is linear in the number of
    /// values, apart from matching <c>anyOf</c>/<c>oneOf</c> alternatives, and the result holds one entry per path however long a list is.
    /// </remarks>
    public static ExtractionQuality Observe(JsonElement value, JsonElement schema) => Observe(value, schema, null);

    /// <summary>Observes <paramref name="value"/> as <see cref="Observe(JsonElement, JsonElement)"/> does and also runs the consumer's <paramref name="rules"/>.</summary>
    /// <remarks>
    /// A failing per-path rule makes that value invalid and a failing record rule invalidates the values at the paths it names;
    /// both add a <see cref="QualityIssue"/>. A rule that throws counts as a failure; nothing a rule does escapes.
    /// </remarks>
    public static ExtractionQuality Observe(JsonElement value, JsonElement schema, QualityRules? rules)
    {
        var observer = new Observer(schema, rules);
        observer.Visit(value, [schema], "$");
        observer.ApplyRecordRules(value);
        return observer.ToQuality();
    }

    private static IEnumerable<(string Keyword, string Expectation)> ValueViolations(JsonElement value, JsonElement schema) =>
        EnumViolations(value, schema).Concat(KindViolations(value, schema));

    private static IEnumerable<(string Keyword, string Expectation)> EnumViolations(JsonElement value, JsonElement schema)
    {
        if (schema.TryGetProperty("enum", out var allowed) && allowed.ValueKind == JsonValueKind.Array
            && value.ValueKind != JsonValueKind.Null
            && !allowed.EnumerateArray().Any(option => JsonElement.DeepEquals(option, value)))
        {
            yield return ("enum", $"should be one of {allowed.GetRawText()}");
        }
    }

    private static IEnumerable<(string Keyword, string Expectation)> KindViolations(JsonElement value, JsonElement schema) => value.ValueKind switch
    {
        JsonValueKind.String => StringViolations(value.GetString() ?? string.Empty, schema),
        JsonValueKind.Number => NumberViolations(value, schema),
        JsonValueKind.Array => ArrayViolations(value.GetArrayLength(), schema),
        _ => [],
    };

    private static IEnumerable<(string Keyword, string Expectation)> StringViolations(string text, JsonElement schema)
    {
        if (schema.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.String
            && !MatchesFormat(text, format.GetString()))
        {
            yield return ("format", $"should be a valid {format.GetString()}");
        }

        if (Bound(schema, "minLength") is { } minLength && text.EnumerateRunes().Count() < minLength.GetDouble())
        {
            yield return ("minLength", $"should have at least {minLength.GetRawText()} characters");
        }

        if (Bound(schema, "maxLength") is { } maxLength && text.EnumerateRunes().Count() > maxLength.GetDouble())
        {
            yield return ("maxLength", $"should have at most {maxLength.GetRawText()} characters");
        }

        if (schema.TryGetProperty("pattern", out var pattern) && pattern.ValueKind == JsonValueKind.String
            && !MatchesPattern(text, pattern.GetString()!))
        {
            yield return ("pattern", $"should match the pattern {pattern.GetRawText()}");
        }
    }

    private static IEnumerable<(string Keyword, string Expectation)> ArrayViolations(int count, JsonElement schema)
    {
        if (Bound(schema, "minItems") is { } minimum && count < minimum.GetDouble())
        {
            yield return ("minItems", $"should have at least {minimum.GetRawText()} items");
        }

        if (Bound(schema, "maxItems") is { } maximum && count > maximum.GetDouble())
        {
            yield return ("maxItems", $"should have at most {maximum.GetRawText()} items");
        }
    }

    private static IEnumerable<(string Keyword, string Expectation)> NumberViolations(JsonElement value, JsonElement schema)
    {
        if (Bound(schema, "minimum") is { } minimum && Compare(value, minimum) < 0)
        {
            yield return ("minimum", $"should be at least {minimum.GetRawText()}");
        }

        if (Bound(schema, "exclusiveMinimum") is { } exclusiveMinimum && Compare(value, exclusiveMinimum) <= 0)
        {
            yield return ("exclusiveMinimum", $"should be greater than {exclusiveMinimum.GetRawText()}");
        }

        if (Bound(schema, "maximum") is { } maximum && Compare(value, maximum) > 0)
        {
            yield return ("maximum", $"should be at most {maximum.GetRawText()}");
        }

        if (Bound(schema, "exclusiveMaximum") is { } exclusiveMaximum && Compare(value, exclusiveMaximum) >= 0)
        {
            yield return ("exclusiveMaximum", $"should be less than {exclusiveMaximum.GetRawText()}");
        }
    }

    private sealed class Observer(JsonElement root, QualityRules? rules)
    {
        private readonly Dictionary<string, Field> _fields = new(StringComparer.Ordinal);
        private readonly List<Field> _order = [];
        private readonly Dictionary<string, int> _items = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Path, string Keyword), Issue> _issues = [];
        private readonly List<Issue> _issueOrder = [];

        // Returns whether the value holds a filled non-boolean leaf, so a list knows it without walking its items twice.
        public bool Visit(JsonElement value, IReadOnlyList<JsonElement> schemas, string path)
        {
            var applicable = Applicable(value, schemas);
            switch (value.ValueKind)
            {
                case JsonValueKind.Object when value.EnumerateObject().Any():
                    var filledObject = false;
                    foreach (var property in value.EnumerateObject())
                    {
                        var segment = IsMapKey(applicable, property.Name) ? "*" : property.Name;
                        filledObject |= Visit(property.Value, PropertySchemas(applicable, property.Name), $"{path}.{segment}");
                    }

                    return filledObject;
                case JsonValueKind.Array:
                    var itemPath = path + "[]";
                    var itemSchemas = applicable.Select(schema => schema.TryGetProperty("items", out var items) ? items : default)
                        .Where(items => items.ValueKind == JsonValueKind.Object).ToList();
                    var filledList = false;
                    foreach (var item in value.EnumerateArray())
                    {
                        _items[itemPath] = _items.GetValueOrDefault(itemPath) + 1;
                        filledList |= Visit(item, itemSchemas, itemPath);
                    }

                    Record(value, applicable, path, filledList);
                    return filledList;
                default:
                    var filled = value.ValueKind switch
                    {
                        JsonValueKind.String => !string.IsNullOrWhiteSpace(value.GetString()),
                        JsonValueKind.Number => true,
                        _ => false,
                    };
                    Record(value, applicable, path, filled);
                    return filled;
            }
        }

        public void ApplyRecordRules(JsonElement value)
        {
            foreach (var rule in rules?.Records ?? [])
            {
                List<QualityIssue?> found;
                try
                {
                    found = [.. (IEnumerable<QualityIssue>?)rule(value) ?? []];
                }
                catch (Exception exception)
                {
                    found = [new QualityIssue("$", $"A record rule failed: {Describe(exception)}")];
                }

                foreach (var issue in found.OfType<QualityIssue>())
                {
                    if (string.IsNullOrEmpty(issue.Path))
                    {
                        continue;
                    }

                    var keyword = issue.Keyword ?? "rule";
                    var reason = issue.Reason ?? string.Empty;
                    var count = Math.Max(1, issue.Count);
                    var existing = _issueOrder.Find(known => known.Path == issue.Path && known.Keyword == keyword && known.Reason == reason);
                    if (existing is null)
                    {
                        existing = new Issue(issue.Path, keyword, reason);
                        _issueOrder.Add(existing);
                    }

                    existing.Count = (int)Math.Min((long)existing.Count + count, int.MaxValue);
                    if (_fields.TryGetValue(issue.Path, out var field))
                    {
                        field.Invalidated += Math.Clamp(count, 0, Math.Max(0, field.Valid - field.Invalidated));
                    }
                }
            }
        }

        public ExtractionQuality ToQuality()
        {
            var fields = _order.Select(field =>
            {
                var count = Math.Max(field.Present, OccurrencesOf(field.Path));
                return new FieldObservation(
                    field.Path,
                    count,
                    field.Filled,
                    Math.Clamp(field.Valid + count - field.Present - field.Invalidated, 0, count),
                    field.Fingerprint.ToString("x16", CultureInfo.InvariantCulture),
                    field.LongestString is { } longest ? (int)BitOperations.RoundUpToPowerOf2((uint)longest) : null);
            }).ToList();
            return new ExtractionQuality(
                [.. fields.Where(field => field.Filled > 0).Select(field => field.Path)],
                [.. _issueOrder.Select(issue => new QualityIssue(issue.Path, issue.Keyword, issue.Reason, issue.Count))],
                fields);
        }

        // A property outside lists occurs once; inside one it occurs once per item of its innermost list, present or not.
        private int OccurrencesOf(string path)
        {
            if (path.EndsWith("[]", StringComparison.Ordinal))
            {
                return 0;
            }

            var end = path.LastIndexOf("[]", StringComparison.Ordinal);
            return end < 0 ? 1 : _items.GetValueOrDefault(path[..(end + 2)]);
        }

        private void Record(JsonElement value, List<JsonElement> schemas, string path, bool filled)
        {
            if (!_fields.TryGetValue(path, out var field))
            {
                field = new Field(path);
                _fields.Add(path, field);
                _order.Add(field);
            }

            field.Present++;
            if (filled)
            {
                field.Filled++;
            }

            var violated = schemas.SelectMany(schema => ValueViolations(value, schema)).DistinctBy(violation => violation.Keyword).ToList();
            if (filled)
            {
                violated.AddRange(RuleViolations(value, path));
                violated = [.. violated.DistinctBy(violation => violation.Keyword)];
            }

            foreach (var (keyword, expectation) in violated)
            {
                if (!_issues.TryGetValue((path, keyword), out var issue))
                {
                    issue = new Issue(path, keyword, $"{path} {expectation}.");
                    _issues.Add((path, keyword), issue);
                    _issueOrder.Add(issue);
                }

                issue.Count++;
            }

            if (violated.Count == 0)
            {
                field.Valid++;
            }

            field.Fingerprint = (field.Fingerprint ^ Hash(value)) * 0x100000001B3UL;
            if (value.ValueKind == JsonValueKind.String)
            {
                field.LongestString = Math.Max(field.LongestString ?? 0, value.GetString()!.Length);
            }
        }

        private IEnumerable<(string Keyword, string Expectation)> RuleViolations(JsonElement value, string path)
        {
            foreach (var rule in rules?.ForPath(path) ?? [])
            {
                string? failure = null;
                try
                {
                    if (!rule.IsValid(value))
                    {
                        failure = $"failed the rule '{rule.Name}'";
                    }
                }
                catch (Exception exception)
                {
                    failure = $"failed the rule '{rule.Name}': {Describe(exception)}";
                }

                if (failure is not null)
                {
                    yield return ($"rule:{rule.Name}", failure);
                }
            }
        }

        private static string Describe(Exception exception) => exception.Message.TrimEnd('.');

        private List<JsonElement> Applicable(JsonElement value, IReadOnlyList<JsonElement> schemas)
        {
            var applicable = new List<JsonElement>();
            foreach (var schema in schemas)
            {
                Expand(value, schema, applicable, []);
            }

            return applicable;
        }

        // A value is governed by its schema, the schema's $ref target and the first anyOf/oneOf alternative it matches.
        private void Expand(JsonElement value, JsonElement schema, List<JsonElement> applicable, ImmutableHashSet<string> followed)
        {
            if (schema.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            applicable.Add(schema);
            if (schema.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String
                && reference.GetString() is { } target && (target == "#" || target.StartsWith("#/", StringComparison.Ordinal))
                && !followed.Contains(target) && TryResolve(root, target, out var resolved))
            {
                Expand(value, resolved, applicable, followed.Add(target));
            }

            foreach (var keyword in (string[])["anyOf", "oneOf"])
            {
                if (!schema.TryGetProperty(keyword, out var alternatives) || alternatives.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var alternative in alternatives.EnumerateArray())
                {
                    if (alternative.ValueKind == JsonValueKind.Object && alternative.TryGetProperty("type", out var alternativeType)
                        && !MatchesType(value, alternativeType))
                    {
                        continue;
                    }

                    var problems = new List<string>();
                    Check(value, alternative, root, "$", problems, followed, Mode.Decisive);
                    if (problems.Count == 0)
                    {
                        Expand(value, alternative, applicable, followed);
                        break;
                    }
                }
            }
        }

        // Keys only additionalProperties matches come from the data, so they fold into one path instead of one per key.
        private static bool IsMapKey(List<JsonElement> applicable, string name)
        {
            var mapped = false;
            foreach (var schema in applicable)
            {
                if (schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object
                    && properties.TryGetProperty(name, out _))
                {
                    return false;
                }

                mapped |= schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.Object;
            }

            return mapped;
        }

        private static List<JsonElement> PropertySchemas(List<JsonElement> applicable, string name)
        {
            var schemas = new List<JsonElement>();
            foreach (var schema in applicable)
            {
                if (schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object
                    && properties.TryGetProperty(name, out var property))
                {
                    schemas.Add(property);
                }
                else if (schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.Object)
                {
                    schemas.Add(additional);
                }
            }

            return schemas;
        }

        // A list's own path hashes only its length; its items are hashed at the item path.
        private static ulong Hash(JsonElement value)
        {
            var kind = (byte)value.ValueKind;
            var content = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString()!,
                JsonValueKind.Number => value.GetRawText(),
                JsonValueKind.Array => value.GetArrayLength().ToString(CultureInfo.InvariantCulture),
                _ => string.Empty,
            };
            var bytes = new byte[Encoding.UTF8.GetByteCount(content) + 1];
            bytes[0] = kind;
            Encoding.UTF8.GetBytes(content, bytes.AsSpan(1));
            return BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(bytes));
        }
    }

    private sealed class Field(string path)
    {
        public string Path { get; } = path;

        public int Present { get; set; }

        public int Filled { get; set; }

        public int Valid { get; set; }

        public int Invalidated { get; set; }

        public ulong Fingerprint { get; set; } = 0xcbf29ce484222325UL;

        public int? LongestString { get; set; }
    }

    private sealed class Issue(string path, string keyword, string reason)
    {
        public string Path { get; } = path;

        public string Keyword { get; } = keyword;

        public string Reason { get; } = reason;

        public int Count { get; set; }
    }
}
