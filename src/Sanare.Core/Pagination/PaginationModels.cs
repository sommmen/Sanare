using Sanare.Abstractions;
using Sanare.Abstractions.Diagnostics;
using Sanare.Abstractions.Plans;
using Sanare.Core.Runtime;
using Sanare.Core.Schema;

namespace Sanare.Core.Pagination;

/// <summary>Inputs for one pagination run. Run IDs must be unique among active runs.</summary>
public sealed record PaginationRequest(string RunId, ExtractionPlan Plan, SchemaDescriptor Schema, Uri StartUrl, string SourceId, PaginationPolicy Policy, IPageSource PageSource);

/// <summary>A raw extracted item and its page provenance, ready for validation and materialization.</summary>
public sealed record PaginationItem(ExtractionOutcome Outcome, int PageNumber, Uri PageUrl);

public enum PaginationTerminationReason { Completed, PaginationCapReached, ItemCapReached, LoopDetected, PageFailed, Cancelled }

public sealed record PaginationPageTiming(int PageNumber, TimeSpan Elapsed);

public sealed record PaginationSummary(
    int PagesFetched,
    int ItemsYielded,
    int ItemsDeduped,
    PaginationTerminationReason TerminationReason,
    ScrapeStatus Status,
    IReadOnlyList<PaginationPageTiming> PageTimings,
    IReadOnlyList<ScrapeDiagnostic> Diagnostics);

/// <summary>The runner projects raw outcomes into its own validated <see cref="ScrapeItem{T}"/> stream.</summary>
public interface IPaginationDriver
{
    IAsyncEnumerable<PaginationItem> StreamAsync(PaginationRequest request, CancellationToken cancellationToken = default);
    ValueTask<PaginationSummary?> GetSummaryAsync(string runId, CancellationToken cancellationToken = default);
}
