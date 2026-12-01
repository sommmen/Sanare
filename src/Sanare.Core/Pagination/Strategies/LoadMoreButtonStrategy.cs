namespace Sanare.Core.Pagination.Strategies;

/// <summary>Declared for validation; click mechanics belong to the browser tier.</summary>
public sealed class LoadMoreButtonStrategy : IPaginationStrategy
{
    public const int DefaultMaxClicks = 50;

    public NextPage ResolveNext(PageContext context) =>
        NextPage.Failed("LoadMoreButton pagination requires the browser tier.", "SNR-PAG-003");
}
