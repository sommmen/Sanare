namespace Sanare.Core.Pagination.Strategies;

/// <summary>Declared for validation; scroll mechanics belong to the browser tier.</summary>
public sealed class InfiniteScrollStrategy : IPaginationStrategy
{
    public const int DefaultMaxScrolls = 50;

    public NextPage ResolveNext(PageContext context) =>
        NextPage.Failed("InfiniteScroll pagination requires the browser tier.", "SNR-PAG-003");
}
