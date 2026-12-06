using System.Text.Json;

namespace Sanare.Core.Scripting;

/// <summary>One script's health at the end of a pass.</summary>
/// <param name="Script">The script's file name in its <see cref="ScriptStore"/>.</param>
/// <param name="Health">Its health after the last page of the pass that used it.</param>
public sealed record ScriptRunHealth(string Script, ScriptHealth Health);

/// <summary>A field whose status differs from the previous pass.</summary>
/// <param name="Script">The script's file name.</param>
/// <param name="Path">The path of the field.</param>
/// <param name="From">The status in the previous pass.</param>
/// <param name="To">The status in this pass.</param>
public sealed record HealthChange(string Script, string Path, ScriptHealthStatus From, ScriptHealthStatus To);

/// <summary>The health of the scripts one <see cref="ExtractionRun"/> used, and how it changed since the pass before.</summary>
/// <param name="Status">The worst status of any script.</param>
/// <param name="Scripts">One entry per script the pass used.</param>
/// <param name="Worsened">Fields whose status got worse since the previous pass; empty for the first pass.</param>
/// <param name="Recovered">Fields whose status got better since the previous pass; empty for the first pass.</param>
public sealed record ExtractionRunHealth(
    ScriptHealthStatus Status,
    IReadOnlyList<ScriptRunHealth> Scripts,
    IReadOnlyList<HealthChange> Worsened,
    IReadOnlyList<HealthChange> Recovered)
{
    /// <summary>Gets the health of a pass that used no script, or of a run built without health.</summary>
    public static ExtractionRunHealth Empty { get; } = new(ScriptHealthStatus.Healthy, [], [], []);

    /// <summary>Gets the reasons of every script that is not healthy, each prefixed with its script file.</summary>
    public IEnumerable<string> Reasons => Scripts.SelectMany(script => script.Health.Reasons.Select(reason => $"{script.Script}: {reason}"));

    /// <summary>Summarizes the health of the scripts that produced <paramref name="results"/>, for example the result of <see cref="ScriptedExtractor.ExtractBatchAsync"/>.</summary>
    /// <param name="results">One pass over a set of pages.</param>
    /// <param name="previous">The summary of the pass before, to report which fields got worse or recovered, or <see langword="null"/> for none.</param>
    public static ExtractionRunHealth From(IEnumerable<BatchExtractionResult> results, ExtractionRunHealth? previous)
    {
        var scripts = new Dictionary<string, ScriptHealth>(StringComparer.Ordinal);
        foreach (var extraction in results.Select(result => result.Extraction).OfType<ScriptedExtraction<JsonElement>>())
        {
            scripts[Path.GetFileName(extraction.Script.Path)] = extraction.Health;
        }

        var current = scripts.Select(script => new ScriptRunHealth(script.Key, script.Value)).ToList();
        var status = current.Count == 0 ? ScriptHealthStatus.Healthy : current.Max(script => script.Health.Status);
        var worsened = new List<HealthChange>();
        var recovered = new List<HealthChange>();
        if (previous is not null)
        {
            var before = StatusesOf(previous.Scripts);
            var now = StatusesOf(current);
            foreach (var key in before.Keys.Union(now.Keys).Where(key => scripts.ContainsKey(key.Script)))
            {
                var from = before.GetValueOrDefault(key, ScriptHealthStatus.Healthy);
                var to = now.GetValueOrDefault(key, ScriptHealthStatus.Healthy);
                if (to != from)
                {
                    (to > from ? worsened : recovered).Add(new HealthChange(key.Script, key.Path, from, to));
                }
            }
        }

        return new ExtractionRunHealth(status, current, worsened, recovered);
    }

    private static Dictionary<(string Script, string Path), ScriptHealthStatus> StatusesOf(IEnumerable<ScriptRunHealth> scripts) =>
        scripts
            .SelectMany(script => script.Health.Paths.Select(path => (Key: (script.Script, path.Path), path.Status)))
            .ToDictionary(entry => entry.Key, entry => entry.Status);
}
