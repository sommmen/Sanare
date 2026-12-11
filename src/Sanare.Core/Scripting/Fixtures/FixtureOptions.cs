namespace Sanare.Core.Scripting;

/// <summary>How much a <see cref="FixtureStore"/> keeps: how large one captured page may be and how many pages are kept per script and in total.</summary>
public sealed record FixtureOptions
{
    /// <summary>The smallest <see cref="MaxTrimmedBytes"/>, so a truncated page still holds its marker and some content.</summary>
    public const int MinTrimmedBytes = 1024;

    /// <summary>Gets how large a page may be after trimming, in UTF-8 bytes and before gzip; defaults to 512 KB. A larger page is cut at a tag boundary, ends with a <c>&lt;!-- sanare:truncated --&gt;</c> comment and is flagged <see cref="Fixture.Truncated"/>.</summary>
    public int MaxTrimmedBytes { get; init; } = 512 * 1024;

    /// <summary>Gets how many fixtures one script keeps; defaults to 5 and must be at least 2. The newest fixture with a baseline is pinned and always kept, and the newest others fill the remaining places.</summary>
    public int MaxPerScript { get; init; } = 5;

    /// <summary>Gets how many bytes all fixture files may take together, compressed, across every script; defaults to 50 MB. The oldest unpinned fixture of any script is evicted first. Pinned fixtures and the one just captured are never evicted, so the folder can exceed this when only those are left.</summary>
    public long MaxTotalBytes { get; init; } = 50L * 1024 * 1024;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxTrimmedBytes, MinTrimmedBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxPerScript, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxTotalBytes, 1);
    }
}
