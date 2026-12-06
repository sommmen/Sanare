namespace Sanare.Core.Extraction;

/// <summary>How good one extraction result is, observed once per leaf path of the data.</summary>
/// <param name="FilledPaths">The paths filled in at least one occurrence; a list's items share one path such as <c>$.items[].price</c>.</param>
/// <param name="Issues">One entry per path and schema keyword that values at that path violate; empty when every value passes.</param>
/// <param name="Fields">One observation per path, in the order the paths first appear in the data.</param>
/// <remarks>Purely informational: nothing here changes what an extraction returns or throws. No extracted value is kept, only hashes and counts.</remarks>
public sealed record ExtractionQuality(IReadOnlyList<string> FilledPaths, IReadOnlyList<QualityIssue> Issues, IReadOnlyList<FieldObservation> Fields)
{
    /// <summary>Gets a quality with nothing observed, for results built without observation.</summary>
    public static ExtractionQuality Empty { get; } = new([], [], []);
}

/// <summary>What was seen at one path of the extracted data, aggregated over every list item that shares the path.</summary>
/// <param name="Path">The path: <c>$.a.b</c> for properties, a <c>[]</c> segment for list items, as in <c>$.items[].price</c>. A list is also observed at its own path.</param>
/// <param name="Count">How many values sit at the path: one outside lists, one per item inside them.</param>
/// <param name="Filled">How many of them carry data: a non-blank string, any number or a list with a filled item. <c>null</c>, booleans and empty objects never do.</param>
/// <param name="Valid">How many of them pass the value keywords their schema puts on them, such as <c>pattern</c> or <c>minimum</c>; a value without keywords passes.</param>
/// <param name="Fingerprint">A short, stable hash of every value at the path, so equal data gives equal fingerprints.</param>
/// <param name="LengthBucket">The longest string at the path rounded up to a power of two (UTF-16 code units), or <see langword="null"/> when no value is a string.</param>
public sealed record FieldObservation(string Path, int Count, int Filled, int Valid, string Fingerprint, int? LengthBucket)
{
    /// <summary>Gets whether none, some or all of the values at the path carry data.</summary>
    public FillLevel Fill => Filled == 0 ? FillLevel.Empty : Filled < Count ? FillLevel.Partial : FillLevel.Full;
}

/// <summary>How many of the values at a path carry data.</summary>
public enum FillLevel
{
    /// <summary>No value carries data.</summary>
    Empty,

    /// <summary>Some list items carry data and others do not.</summary>
    Partial,

    /// <summary>Every value carries data.</summary>
    Full,
}

/// <summary>A schema keyword that values at a path violate.</summary>
/// <param name="Path">The path, in the same form as <see cref="FieldObservation.Path"/>.</param>
/// <param name="Keyword">The violated keyword, such as <c>pattern</c> or <c>maximum</c>.</param>
/// <param name="Reason">What the keyword expects, without the offending value.</param>
/// <param name="Count">How many values at the path violate it.</param>
public sealed record QualityIssue(string Path, string Keyword, string Reason, int Count)
{
    /// <summary>Creates an issue raised by a whole-record rule: keyword <c>rule</c>, one value at <paramref name="path"/>.</summary>
    /// <param name="path">The path the problem concerns.</param>
    /// <param name="message">What is wrong, without the offending value.</param>
    public QualityIssue(string path, string message)
        : this(path, "rule", message, 1)
    {
    }
}
