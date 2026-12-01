namespace Sanare.Abstractions;

/// <summary>
/// A single item yielded by <see cref="IScrapeRunner.StreamAsync{TItem}"/> as pages arrive.
/// </summary>
/// <remarks>
/// Shaped after <c>PagedItem&lt;T&gt;</c> from docs/features/pagination-engine.md; the pagination engine
/// produces one per yielded item.
/// </remarks>
/// <param name="Value">The extracted, validated item.</param>
/// <param name="PageNumber">The 1-based page the item was found on.</param>
/// <param name="PageUrl">The URL of the page the item was found on.</param>
/// <param name="Observations">Per-field observations for this item.</param>
public sealed record ScrapeItem<T>(
    T Value,
    int PageNumber,
    string PageUrl,
    IReadOnlyList<FieldObservation> Observations);
