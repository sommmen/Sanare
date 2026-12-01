namespace Sanare.Core.Pagination.Strategies;

/// <summary>Single-page lister: the only stop condition is that no further page is ever requested.</summary>
public sealed class NoPaginationStrategy : IPaginationStrategy
{
    public NextPage ResolveNext(PageContext context) => NextPage.End;
}
