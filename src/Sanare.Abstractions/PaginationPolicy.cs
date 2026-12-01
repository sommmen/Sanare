namespace Sanare.Abstractions;

/// <summary>
/// Overrides the pagination behaviour a plan would otherwise use by default. Interpreted by
/// <c>Sanare.Core.Pagination.PaginationDriver</c>; see docs/features/pagination-engine.md.
/// </summary>
public sealed record PaginationPolicy
{
    /// <summary>The lowest page cap the engine accepts.</summary>
    public const int MinMaxPages = 1;

    /// <summary>The page cap ceiling; larger requests are clamped with a warning.</summary>
    public const int MaxMaxPages = 10_000;

    /// <summary>The lowest item cap the engine accepts.</summary>
    public const int MinMaxItems = 1;

    /// <summary>The item cap ceiling.</summary>
    public const int MaxMaxItems = 1_000_000;

    /// <summary>Strategy used to discover subsequent pages.</summary>
    public required PaginationStrategy Strategy { get; init; }

    /// <summary>Maximum number of pages to fetch. Clamped into 1…10,000, default 100.</summary>
    public int MaxPages { get; init; } = 100;

    /// <summary>Maximum number of items to yield across all pages. Clamped into 1…1,000,000; <see langword="null"/> means uncapped.</summary>
    public int? MaxItems { get; init; }

    /// <summary>
    /// Whether <see cref="MaxItems"/> was explicitly requested by the caller (<see langword="true"/>) or is a
    /// configured default taken from the plan (<see langword="false"/>). Reaching a caller-requested cap is a
    /// normal success; reaching a configured default is a partial result (<c>SNR-PAG-006</c>).
    /// </summary>
    public bool CapWasCallerRequested { get; init; } = true;

    /// <summary>Minimum delay observed between page fetches. Defaults to 750 ms.</summary>
    public TimeSpan InterPageDelay { get; init; } = TimeSpan.FromMilliseconds(750);

    /// <summary><see cref="MaxPages"/> clamped into the supported 1…10,000 window.</summary>
    public int ClampedMaxPages => Math.Clamp(MaxPages, MinMaxPages, MaxMaxPages);

    /// <summary><see cref="MaxItems"/> clamped into the supported 1…1,000,000 window, or <see langword="null"/> when uncapped.</summary>
    public int? ClampedMaxItems => MaxItems is { } items ? Math.Clamp(items, MinMaxItems, MaxMaxItems) : null;

    /// <summary>Fetch only the first page.</summary>
    public static PaginationPolicy None(int? maxItems = null) => Create(PaginationStrategy.None, 1, maxItems);

    /// <summary>Follow a next link.</summary>
    public static PaginationPolicy NextLink(int maxPages = 100, int? maxItems = null) => Create(PaginationStrategy.NextLink, maxPages, maxItems);

    /// <summary>Increment a page-number parameter.</summary>
    public static PaginationPolicy PageNumber(int maxPages = 100, int? maxItems = null) => Create(PaginationStrategy.PageNumber, maxPages, maxItems);

    /// <summary>Advance an offset/limit parameter pair.</summary>
    public static PaginationPolicy Offset(int maxPages = 100, int? maxItems = null) => Create(PaginationStrategy.Offset, maxPages, maxItems);

    /// <summary>Follow an opaque cursor token.</summary>
    public static PaginationPolicy Cursor(int maxPages = 100, int? maxItems = null) => Create(PaginationStrategy.Cursor, maxPages, maxItems);

    /// <summary>Click a "load more" button (browser tier only).</summary>
    public static PaginationPolicy LoadMoreButton(int maxPages = 100, int? maxItems = null) => Create(PaginationStrategy.LoadMoreButton, maxPages, maxItems);

    /// <summary>Scroll to load more items (browser tier only).</summary>
    public static PaginationPolicy InfiniteScroll(int maxPages = 100, int? maxItems = null) => Create(PaginationStrategy.InfiniteScroll, maxPages, maxItems);

    private static PaginationPolicy Create(PaginationStrategy strategy, int maxPages, int? maxItems) =>
        new() { Strategy = strategy, MaxPages = maxPages, MaxItems = maxItems };
}
