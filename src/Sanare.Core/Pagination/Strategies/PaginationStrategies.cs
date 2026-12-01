using Sanare.Abstractions;

namespace Sanare.Core.Pagination.Strategies;

internal static class PaginationStrategies
{
    public static IPaginationStrategy Create(PaginationStrategy strategy) => strategy switch
    {
        PaginationStrategy.None => new NoPaginationStrategy(),
        PaginationStrategy.NextLink => new NextLinkStrategy(),
        PaginationStrategy.PageNumber => new PageNumberStrategy(),
        PaginationStrategy.Offset => new OffsetStrategy(),
        PaginationStrategy.Cursor => new CursorStrategy(),
        PaginationStrategy.LoadMoreButton => new LoadMoreButtonStrategy(),
        PaginationStrategy.InfiniteScroll => new InfiniteScrollStrategy(),
        _ => throw new ArgumentOutOfRangeException(nameof(strategy), strategy, null),
    };
}
