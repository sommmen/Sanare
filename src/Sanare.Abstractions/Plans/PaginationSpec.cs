namespace Sanare.Abstractions.Plans;

/// <summary>
/// A plan's default pagination behaviour. See docs/sanare/tech-design.md §10.1.1
/// (<c>pagination: { "strategy": "NextLink", "nextSelector": ..., "maxPages": ..., "itemKey": ... }</c>).
/// </summary>
/// <param name="Strategy">
/// The strategy used to discover subsequent pages. Shares <see cref="Abstractions.PaginationStrategy"/>
/// with <see cref="PaginationPolicy"/> (docs/features/extraction-plan-model.md's file tree lists a
/// second <c>PaginationStrategy.cs</c> under <c>Plans/</c>, but the strategy vocabulary is identical in
/// both places — see docs/features/pagination-engine.md "Strategy semantics" — so v0.1 reuses the single
/// existing enum rather than declaring a duplicate type with the same name and members).
/// </param>
/// <param name="NextSelector">Selector (or link relation) used by <see cref="PaginationStrategy.NextLink"/>.</param>
/// <param name="MaxPages">Upper bound on pages fetched; validated into 1–10,000 by <c>IPlanValidator</c>.</param>
/// <param name="ItemKey">
/// A JSON pointer/path identifying the field used to de-duplicate items across pages, e.g. <c>"$.products[*].sku"</c>.
/// </param>
/// <param name="MaxItems">
/// Optional upper bound on total items collected across all pages; validated into 1–1,000,000 by
/// <c>IPlanValidator</c> when set. <see langword="null"/> means no item-count cap.
/// </param>
/// <param name="UrlTemplate">
/// URL template for the <see cref="PaginationStrategy.PageNumber"/>, <see cref="PaginationStrategy.Offset"/>
/// and <see cref="PaginationStrategy.Cursor"/> strategies, containing <c>{page}</c>, <c>{offset}</c>/<c>{limit}</c>
/// or <c>{cursor}</c> respectively. Resolved against the current page URL when relative.
/// </param>
/// <param name="CursorPointer">RFC 6901 JSON pointer to the next-page token in a JSON payload (<see cref="PaginationStrategy.Cursor"/>).</param>
/// <param name="TotalPagesLocator">
/// Optional CSS selector (HTML) or JSON pointer (JSON) whose value is the total page count
/// (<see cref="PaginationStrategy.PageNumber"/>).
/// </param>
/// <param name="Limit">Page size substituted for <c>{limit}</c> and used to detect a short final page (<see cref="PaginationStrategy.Offset"/>).</param>
/// <remarks>
/// Pure plan-time shape; interpreting it is the job of <c>Sanare.Core.Pagination.PaginationDriver</c>.
/// </remarks>
public sealed record PaginationSpec(
    PaginationStrategy Strategy,
    string? NextSelector = null,
    int MaxPages = 1,
    string? ItemKey = null,
    int? MaxItems = null,
    string? UrlTemplate = null,
    string? CursorPointer = null,
    string? TotalPagesLocator = null,
    int? Limit = null)
{
    /// <summary>The default: only the first page is fetched.</summary>
    public static PaginationSpec None { get; } = new(PaginationStrategy.None);
}
