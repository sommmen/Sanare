namespace Sanare.Core.Scripting;

/// <summary>How much a <see cref="SessionLog"/> keeps: how many transcripts and how large each may grow.</summary>
public sealed record SessionLogOptions
{
    /// <summary>Gets how many transcripts are kept; the oldest are deleted when a new session starts. <c>0</c> disables transcripts.</summary>
    public int MaxSessions { get; init; } = 200;

    /// <summary>Gets how many UTF-8 bytes one text field (a prompt, an assistant message, a tool call's arguments or result, a script) keeps; the rest is replaced by a <c>[truncated N bytes]</c> marker.</summary>
    public int MaxFieldBytes { get; init; } = 16 * 1024;

    /// <summary>Gets roughly how many bytes one transcript file may hold; after that only a <c>truncated</c> event and the <c>end</c> event are written.</summary>
    public int MaxTranscriptBytes { get; init; } = 2 * 1024 * 1024;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(MaxSessions);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxFieldBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxTranscriptBytes, 1);
    }
}
