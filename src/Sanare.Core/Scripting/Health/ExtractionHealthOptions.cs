using Sanare.Core.Extraction;

namespace Sanare.Core.Scripting;

/// <summary>How a <see cref="ScriptHealthStore"/> judges a script: how much history it keeps and how large a drop counts as decay.</summary>
public sealed record ExtractionHealthOptions
{
    /// <summary>Gets how many of the latest values per field the rolling window holds.</summary>
    public int WindowSize { get; init; } = 50;

    /// <summary>Gets how many values of a field must have been seen before its baseline is frozen; until then the field is healthy.</summary>
    public int MinSamples { get; init; } = 10;

    /// <summary>Gets how far a rate must fall below its baseline, as a fraction, for the field to be <see cref="ScriptHealthStatus.Decayed"/>.</summary>
    public double DropThreshold { get; init; } = 0.3;

    /// <summary>Gets how far a rate must fall below its baseline, as a fraction, for the field to be <see cref="ScriptHealthStatus.Degraded"/>; smaller drops are noise.</summary>
    public double DegradedThreshold { get; init; } = 0.15;

    /// <summary>Gets the lowest baseline rate that is watched; a field filled or valid less often than this stays quiet.</summary>
    public double MinBaseline { get; init; } = 0.5;

    /// <summary>Gets the consumer's checks on extracted values; a failing value counts as not valid, like a broken schema keyword. See <see cref="QualityRules"/>.</summary>
    public QualityRules Rules { get; init; } = new();

    /// <summary>Gets whether a field that varied at its baseline but now returns one identical value on every recent page is <see cref="ScriptHealthStatus.Decayed"/>.</summary>
    public bool DetectConstantValues { get; init; } = true;

    /// <summary>Gets how many of the latest distinct pages must return one identical value for a field before that counts as constant; capped at <see cref="WindowSize"/>, and a window under two pages never flags a constant.</summary>
    public int MinDistinctPages { get; init; } = 5;

    /// <summary>Gets the share of distinct values among a field's first <see cref="MinSamples"/> pages that it needs to be watched for constant values; a field that was always constant, such as a currency code or a boolean, stays quiet.</summary>
    public double MinBaselineVariety { get; init; } = 0.5;

    /// <summary>Gets the paths, as in <see cref="FieldObservation.Path"/>, that are never judged for constant values.</summary>
    public IReadOnlyCollection<string> ConstantValueExcludedPaths { get; init; } = [];

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(WindowSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MinSamples, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MinSamples, WindowSize);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(DegradedThreshold, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(DegradedThreshold, DropThreshold);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(DropThreshold, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(MinBaseline);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MinBaseline, 1);
        ArgumentNullException.ThrowIfNull(Rules);
        ArgumentNullException.ThrowIfNull(ConstantValueExcludedPaths);
        if (!DetectConstantValues)
        {
            return;
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(MinDistinctPages, 2);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(MinBaselineVariety, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MinBaselineVariety, 1);
    }
}
