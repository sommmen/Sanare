using System.Runtime.CompilerServices;
using Sanare.Abstractions;
using Sanare.Abstractions.Diagnostics;
using Sanare.Abstractions.Internal;
using Sanare.Core.Schema;
using Sanare.Core.Schema.Materialization;

namespace Sanare.Core.Pagination;

/// <summary>
/// Projects a <see cref="IPaginationDriver"/> run into the validated <see cref="ScrapeItem{T}"/> stream both
/// runners expose through <see cref="IScrapeRunner.StreamAsync{TItem}"/>.
/// </summary>
/// <remarks>
/// Terminal failures throw <see cref="ScrapeStreamException"/>: an invalid plan, an item that fails schema
/// validation, or a run that ends in failure before yielding anything. A run that fails after yielding items
/// ends quietly so the items already delivered stay usable; its status is in the driver's summary.
/// </remarks>
public static class ScrapeItemStream
{
    public static async IAsyncEnumerable<ScrapeItem<TItem>> StreamAsync<TItem>(
        ScrapeRequest request,
        IExtractionPlanProvider plans,
        ISchemaDeriver schemas,
        ISchemaValidator validator,
        IDocumentMaterializer materializer,
        IPaginationDriver driver,
        Func<string, IPageSource> pageSourceFactory,
        TimeSpan? interPageDelay = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
        where TItem : class
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var validation = RequestValidator.Validate(request);
        if (validation.FailureStatus is { } failureStatus)
        {
            throw new ScrapeStreamException(failureStatus, validation.Diagnostics);
        }

        var normalized = validation.NormalizedRequest!;
        var sourceId = normalized.SourceId!;
        var schema = schemas.Derive<TItem>(normalized.Culture ?? "en-US");
        if (!plans.TryGet(sourceId, typeof(TItem), out var plan))
        {
            throw new ScrapeStreamException(ScrapeStatus.NoPlanAvailable,
                [.. validation.Diagnostics, new ScrapeDiagnostic("SNR-PLAN-001", DiagnosticSeverity.Error, "No approved plan is available.")]);
        }

        var policy = PaginationPolicyResolver.Resolve(plan, normalized);
        if (interPageDelay is { } delay)
        {
            policy = policy with { InterPageDelay = delay };
        }

        var runId = Guid.NewGuid().ToString("N");
        var paginationRequest = new PaginationRequest(
            runId, plan, schema, normalized.Url, sourceId, policy, pageSourceFactory(sourceId));

        var yielded = 0;
        var enumerator = driver.StreamAsync(paginationRequest, cancellationToken).GetAsyncEnumerator(cancellationToken);
        try
        {
            while (true)
            {
                PaginationItem item;
                try
                {
                    if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                    {
                        break;
                    }

                    item = enumerator.Current;
                }
                catch (NotSupportedException exception)
                {
                    throw new ScrapeStreamException(ScrapeStatus.PlanInvalid,
                        [.. validation.Diagnostics, new ScrapeDiagnostic("SNR-PLAN-002", DiagnosticSeverity.Error, exception.Message)], exception);
                }

                var outcome = item.Outcome;
                var itemValidation = validator.Validate(schema, outcome.Values);
                if (!itemValidation.IsValid || outcome.CoercionFailedFields.Count > 0)
                {
                    throw new ScrapeStreamException(ScrapeStatus.SchemaValidationFailed, [.. validation.Diagnostics, .. outcome.Diagnostics]);
                }

                yielded++;
                var observations = schema.Fields.Select(field =>
                {
                    var present = outcome.Values.TryGetValue(field.JsonPointer, out var value) && value is not null;
                    return new FieldObservation(field.JsonPointer, present, present && !outcome.CoercionFailedFields.Contains(field.JsonPointer));
                }).ToArray();
                yield return new ScrapeItem<TItem>(materializer.Materialize<TItem>(outcome.Values), item.PageNumber, item.PageUrl.AbsoluteUri, observations);
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }

        if (await driver.GetSummaryAsync(runId, CancellationToken.None).ConfigureAwait(false) is { } summary)
        {
            var terminalWithoutItems = yielded == 0 && summary.Status is not (ScrapeStatus.Succeeded or ScrapeStatus.Cancelled);
            if (summary.Status == ScrapeStatus.PlanInvalid || terminalWithoutItems)
            {
                throw new ScrapeStreamException(MapFailure(summary), [.. validation.Diagnostics, .. summary.Diagnostics]);
            }
        }
    }

    private static ScrapeStatus MapFailure(PaginationSummary summary)
    {
        if (summary.Status == ScrapeStatus.PlanInvalid)
        {
            return ScrapeStatus.PlanInvalid;
        }

        return summary.Diagnostics.Select(static diagnostic => diagnostic.Code).FirstOrDefault(static code => code is "SNR-FIX-001" or "SNR-ACQ-002" or "SNR-ACQ-003" or "SNR-ACQ-004" or "SNR-ACQ-011") switch
        {
            "SNR-FIX-001" => ScrapeStatus.FixtureNotFound,
            "SNR-ACQ-002" => ScrapeStatus.RateLimited,
            "SNR-ACQ-003" => ScrapeStatus.Blocked,
            "SNR-ACQ-004" => ScrapeStatus.DisallowedByRobots,
            "SNR-ACQ-011" => ScrapeStatus.ChallengePaused,
            _ => summary.Status,
        };
    }
}
