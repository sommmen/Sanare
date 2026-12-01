using Sanare.Abstractions;
using Sanare.Abstractions.Plans;

namespace Sanare.Core.Pagination;

public static class PaginationPolicyResolver
{
    /// <summary>
    /// Effective policy for a run: the request's override, else the plan's declared pagination. An item cap
    /// supplied by the caller (<see cref="ScrapeRequest.MaxItems"/> or an explicit policy cap) is a requested
    /// limit; one inherited from the plan is a configured default.
    /// </summary>
    public static PaginationPolicy Resolve(ExtractionPlan plan, ScrapeRequest request)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(request);

        var policy = request.Pagination ?? new PaginationPolicy
        {
            Strategy = plan.Pagination.Strategy,
            MaxPages = plan.Pagination.MaxPages,
            MaxItems = plan.Pagination.MaxItems,
            CapWasCallerRequested = false,
        };

        if (request.MaxItems is { } requested && (policy.MaxItems is not { } existing || requested <= existing))
        {
            policy = policy with
            {
                MaxItems = requested,
                CapWasCallerRequested = true,
            };
        }

        return policy;
    }
}



