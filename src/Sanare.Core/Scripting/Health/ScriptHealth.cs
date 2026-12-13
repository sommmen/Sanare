namespace Sanare.Core.Scripting;

/// <summary>How far a script's extractions have drifted from what they once looked like.</summary>
public enum ScriptHealthStatus
{
    /// <summary>Nothing has drifted noticeably, or too little has been seen to tell.</summary>
    Healthy,

    /// <summary>A field is filled or valid noticeably less often than at its baseline.</summary>
    Degraded,

    /// <summary>A field is filled or valid far less often than at its baseline.</summary>
    Decayed,
}

/// <summary>The health of one script, judged from its extractions over time.</summary>
/// <param name="Status">The worst status of any field.</param>
/// <param name="Reasons">Why the script is not healthy, one line per field and measure, such as <c>battery.capacityMah fill 48% (baseline 96%)</c>; empty when it is healthy.</param>
/// <param name="Paths">The health of every field that has been seen.</param>
/// <param name="Observations">How many extractions have been recorded for the script.</param>
/// <param name="DecayedSince">When the script was first seen <see cref="ScriptHealthStatus.Decayed"/> in its current spell of decay, or <see langword="null"/> while it is not; see <see cref="ScriptRepairPolicy.RepairDelay"/>.</param>
/// <param name="RejectedReason">Why the consumer rejected the script's data, when it reported that with <see cref="ScriptedExtractor.ReportRejected(System.Uri, System.Text.Json.JsonElement, string?, string)"/> and the script has not been rewritten since; otherwise <see langword="null"/>. A rejection makes the status <see cref="ScriptHealthStatus.Decayed"/>.</param>
public sealed record ScriptHealth(
    ScriptHealthStatus Status,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<PathHealth> Paths,
    int Observations,
    DateTimeOffset? DecayedSince = null,
    string? RejectedReason = null)
{
    internal const string RejectionPrefix = "rejected by consumer: ";

    /// <summary>Gets the health of a script nothing has been recorded for, which is also what a result carries when its health could not be read or written.</summary>
    public static ScriptHealth Healthy { get; } = new(ScriptHealthStatus.Healthy, [], [], 0);
}

/// <summary>The health of one leaf path of a script's data.</summary>
/// <param name="Path">The path, as in <see cref="Sanare.Core.Extraction.FieldObservation.Path"/>.</param>
/// <param name="Status">The worst of the fill, valid and constant-value statuses.</param>
/// <param name="FillRate">The share of values in the rolling window that carry data.</param>
/// <param name="ValidRate">The share of values in the rolling window that pass their schema keywords.</param>
/// <param name="BaselineFill">The fill rate frozen once enough values were seen, or <see langword="null"/> before that.</param>
/// <param name="BaselineValid">The valid rate frozen together with <paramref name="BaselineFill"/>, or <see langword="null"/> before that.</param>
/// <param name="Reasons">Why the path is not healthy; empty when it is.</param>
/// <param name="ReferenceUrls">A few pages where the path was last filled and valid, newest last, to compare a decayed page against.</param>
/// <param name="ConstantPages">How many of the latest distinct pages returned one identical value when that makes the path <see cref="ScriptHealthStatus.Decayed"/>; otherwise 0.</param>
public sealed record PathHealth(
    string Path,
    ScriptHealthStatus Status,
    double FillRate,
    double ValidRate,
    double? BaselineFill,
    double? BaselineValid,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<string> ReferenceUrls,
    int ConstantPages = 0);
