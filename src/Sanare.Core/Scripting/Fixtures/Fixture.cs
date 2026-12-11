namespace Sanare.Core.Scripting;

/// <summary>A captured page of a script, as kept by a <see cref="FixtureStore"/>.</summary>
/// <param name="ScriptFile">The script's file name in its <see cref="ScriptStore"/>.</param>
/// <param name="ContentHash">The hash of the trimmed page, which names its files; two captures of the same trimmed page are one fixture.</param>
/// <param name="Url">The page the fixture was last captured from.</param>
/// <param name="CapturedAt">When the fixture was last captured.</param>
/// <param name="Truncated">Whether the page was over <see cref="FixtureOptions.MaxTrimmedBytes"/> and cut short.</param>
/// <param name="TrimmedBytes">The page's size after trimming and before gzip, in UTF-8 bytes.</param>
/// <param name="Baseline">The JSON the working script returned on this page, or <see langword="null"/> while no accepted script has run on it.</param>
/// <param name="Pinned">Whether this is the script's newest fixture with a baseline, which the per-script cap never evicts.</param>
public sealed record Fixture(
    string ScriptFile,
    string ContentHash,
    Uri Url,
    DateTimeOffset CapturedAt,
    bool Truncated,
    int TrimmedBytes,
    string? Baseline,
    bool Pinned);
