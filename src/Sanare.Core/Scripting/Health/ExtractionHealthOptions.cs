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
    }
}
