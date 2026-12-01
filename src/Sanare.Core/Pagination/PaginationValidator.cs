using Sanare.Abstractions;
using Sanare.Abstractions.Diagnostics;
using Sanare.Abstractions.Plans;

namespace Sanare.Core.Pagination;

public sealed record PaginationValidation(bool IsValid, IReadOnlyList<ScrapeDiagnostic> Diagnostics, int MaxPages, int? MaxItems);

public static class PaginationValidator
{
    public static PaginationValidation Validate(PaginationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var policy = request.Policy;
        var diagnostics = new List<ScrapeDiagnostic>();

        if (policy.Strategy is PaginationStrategy.LoadMoreButton or PaginationStrategy.InfiniteScroll && request.Plan.Tier != AcquisitionTier.Browser)
        {
            diagnostics.Add(new ScrapeDiagnostic(
                "SNR-PAG-003",
                DiagnosticSeverity.Error,
                "Browser-only pagination requires a browser plan.",
                "/pagination/strategy"));
            return new PaginationValidation(false, diagnostics, policy.ClampedMaxPages, policy.ClampedMaxItems);
        }

        if (policy.MaxPages != policy.ClampedMaxPages)
        {
            diagnostics.Add(new ScrapeDiagnostic(
                "SNR-API-003",
                DiagnosticSeverity.Warning,
                $"MaxPages was clamped to {policy.ClampedMaxPages}.",
                "/pagination/maxPages"));
        }

        if (policy.MaxItems is { } items && items != policy.ClampedMaxItems)
        {
            diagnostics.Add(new ScrapeDiagnostic(
                "SNR-API-003",
                DiagnosticSeverity.Warning,
                $"MaxItems was clamped to {policy.ClampedMaxItems}.",
                "/pagination/maxItems"));
        }

        return new PaginationValidation(true, diagnostics, policy.ClampedMaxPages, policy.ClampedMaxItems);
    }
}
