using System.Text.Json;

namespace Sanare.Core.Extraction;

/// <summary>
/// Consumer-defined checks on extracted values, run while an extraction's <see cref="ExtractionQuality"/> is observed.
/// A failing rule makes its value invalid and adds a <see cref="QualityIssue"/>; it never throws and never fails the extraction.
/// </summary>
/// <remarks>
/// Rules live in the process only; they are not stored with a script. Add them before the first extraction: the rule set is not
/// safe to change while extractions run.
/// </remarks>
public sealed class QualityRules
{
    private readonly Dictionary<string, List<PathRule>> _byPath = new(StringComparer.Ordinal);
    private readonly List<Func<JsonElement, IEnumerable<QualityIssue>>> _records = [];

    /// <summary>Gets whether no rule was added.</summary>
    public bool IsEmpty => _byPath.Count == 0 && _records.Count == 0;

    /// <summary>Adds a rule for the values at one path.</summary>
    /// <param name="path">The path in the notation of <see cref="FieldObservation.Path"/>, such as <c>$.battery.capacityMah</c> or <c>$.items[].price</c>.</param>
    /// <param name="isValid">Judges a filled value; it runs for every value at the path, so for each item of a list path. A rule that throws counts as failed for that value.</param>
    /// <param name="name">A short name for the rule, used as the keyword of the issue it raises as <c>rule:&lt;name&gt;</c> and in its reason.</param>
    /// <returns>These rules, to chain calls.</returns>
    /// <remarks>Only filled values are judged: an empty optional path is a fill problem, not a validity problem.</remarks>
    public QualityRules Add(string path, Func<JsonElement, bool> isValid, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(isValid);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!_byPath.TryGetValue(path, out var rules))
        {
            rules = [];
            _byPath.Add(path, rules);
        }

        rules.Add(new PathRule(name, isValid));
        return this;
    }

    /// <summary>Adds a rule over the whole record, for checks across fields such as a discount price that must stay below the price.</summary>
    /// <param name="rule">Returns one <see cref="QualityIssue"/> per problem, naming the path it concerns; the issue's <see cref="QualityIssue.Count"/> values at that path become invalid. A rule that throws is recorded as one issue at <c>$</c>.</param>
    /// <returns>These rules, to chain calls.</returns>
    public QualityRules Add(Func<JsonElement, IEnumerable<QualityIssue>> rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        _records.Add(rule);
        return this;
    }

    internal IReadOnlyList<PathRule> ForPath(string path) => _byPath.TryGetValue(path, out var rules) ? rules : [];

    internal IReadOnlyList<Func<JsonElement, IEnumerable<QualityIssue>>> Records => _records;

    internal sealed record PathRule(string Name, Func<JsonElement, bool> IsValid);
}
