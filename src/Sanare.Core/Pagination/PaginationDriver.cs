using System.Runtime.CompilerServices;
using Sanare.Abstractions;
using Sanare.Abstractions.Diagnostics;
using Sanare.Core.Pagination.Dedupe;
using Sanare.Core.Pagination.Strategies;
using Sanare.Core.Runtime;
using Sanare.Core.Observability;

namespace Sanare.Core.Pagination;

/// <summary>Streams raw per-item outcomes; callers validate and materialize them at their boundary.</summary>
public sealed class PaginationDriver : IPaginationDriver
{
    private const int DefaultSummaryCapacity = 256;
    private readonly IPlanExecutor _executor;
    private readonly TimeProvider _clock;
    private readonly Func<double> _jitter;
    private readonly int _summaryCapacity;
    private readonly ScraperMetrics _metrics;
    private readonly ScraperActivitySource _activities = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, PaginationSummary> _summaries = new(StringComparer.Ordinal);
    private readonly Queue<string> _summaryOrder = new();
    private readonly HashSet<string> _activeRuns = new(StringComparer.Ordinal);

    public PaginationDriver(IPlanExecutor executor, TimeProvider? clock = null, Func<double>? jitter = null, int summaryCapacity = DefaultSummaryCapacity, ScraperMetrics? metrics = null)
    {
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(summaryCapacity);
        _executor = executor;
        _clock = clock ?? TimeProvider.System;
        _jitter = jitter ?? Random.Shared.NextDouble;
        _summaryCapacity = summaryCapacity;
        _metrics = metrics ?? new ScraperMetrics();
    }

    public ValueTask<PaginationSummary?> GetSummaryAsync(string runId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(_summaries.GetValueOrDefault(runId));
        }
    }

    public async IAsyncEnumerable<PaginationItem> StreamAsync(PaginationRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RunId);
        ArgumentNullException.ThrowIfNull(request.Plan);
        ArgumentNullException.ThrowIfNull(request.Schema);
        ArgumentNullException.ThrowIfNull(request.Policy);
        ArgumentNullException.ThrowIfNull(request.PageSource);
        ArgumentNullException.ThrowIfNull(request.StartUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceId);
        Begin(request.RunId);
        var state = new RunState(request.Policy.CapWasCallerRequested);
        try
        {
            Publish(request.RunId, state);
            cancellationToken.ThrowIfCancellationRequested();
            var validation = PaginationValidator.Validate(request);
            state.Diagnostics.AddRange(validation.Diagnostics);
            if (!validation.IsValid)
            {
                state.Reason = PaginationTerminationReason.PageFailed;
                state.StatusOverride = ScrapeStatus.PlanInvalid;
                yield break;
            }

            var strategy = PaginationStrategies.Create(request.Policy.Strategy);
            // ExecuteMany also supports a plan-level cap; the run-wide cap must be applied after de-duplication.
            var executionPlan = request.Plan with { Pagination = request.Plan.Pagination with { MaxItems = null } };
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            var fingerprints = new HashSet<string>(StringComparer.Ordinal);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            var currentUrl = request.StartUrl;
            string? previousCursor = null;
            var pageNumber = 0;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                pageNumber++;
                var started = _clock.GetTimestamp();

                PageContent? content = null;
                ExtractionOutcome[]? outcomes = null;
                Exception? failure = null;
                try
                {
                    using var activity = _activities.StartChild(SpanNames.PaginationPage, request.SourceId, "unresolved", pageNumber);
                    content = await request.PageSource.GetAsync(currentUrl, cancellationToken).ConfigureAwait(false);
                    state.PagesFetched++;
                    _metrics.RecordPaginationPage(request.SourceId);
                    outcomes = _executor.ExecuteMany(executionPlan, content.Body, request.Schema);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    failure = exception;
                }
                finally
                {
                    state.PageTimings.Add(new PaginationPageTiming(pageNumber, _clock.GetElapsedTime(started)));
                    Publish(request.RunId, state);
                }

                if (failure is not null)
                {
                    state.Reason = PaginationTerminationReason.PageFailed;
                    state.Diagnostics.Add(new ScrapeDiagnostic("SNR-PAG-001", DiagnosticSeverity.Error, $"Page {pageNumber} could not be fetched or extracted."));
                    if (failure is PageFetchException fetchException)
                    {
                        state.Diagnostics.Add(new ScrapeDiagnostic(fetchException.Code, DiagnosticSeverity.Error, $"Page {pageNumber} could not be fetched."));
                    }

                    yield break;
                }

                var page = outcomes!;
                var keys = new string?[page.Length];
                var fingerprintKeys = new List<string>(page.Length);
                for (var index = 0; index < page.Length; index++)
                {
                    keys[index] = ItemKeyExtractor.TryGetKey(page[index], request.Plan.Pagination.ItemKey);
                    if (keys[index] is { } key)
                    {
                        fingerprintKeys.Add(key);
                    }
                }

                var fingerprint = fingerprintKeys.Count == page.Length ? PageFingerprint.Compute(fingerprintKeys) : null;
                if (fingerprint is not null && !fingerprints.Add(fingerprint))
                {
                    state.Reason = PaginationTerminationReason.LoopDetected;
                    state.Diagnostics.Add(new ScrapeDiagnostic("SNR-PAG-002", DiagnosticSeverity.Warning, $"Page {pageNumber} repeated a previously seen page."));
                    yield break;
                }

                var newItems = 0;
                for (var index = 0; index < page.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var key = keys[index];
                    state.ItemsExamined++;
                    if (key is null)
                    {
                        state.MissingKeys++;
                    }
                    else if (!seenKeys.Add(key))
                    {
                        state.ItemsDeduped++;
                        _metrics.RecordPaginationDeduped(1, request.SourceId);
                        continue;
                    }

                    newItems++;
                    state.ItemsYielded++;
                    if (validation.MaxItems is { } itemLimit && state.ItemsYielded >= itemLimit)
                    {
                        state.Reason = PaginationTerminationReason.ItemCapReached;
                        state.Diagnostics.Add(new ScrapeDiagnostic("SNR-PAG-006", DiagnosticSeverity.Info, "Pagination stopped at the configured item cap."));
                    }

                    Publish(request.RunId, state);
                    yield return new PaginationItem(page[index], pageNumber, content!.FinalUrl);
                    if (state.Reason == PaginationTerminationReason.ItemCapReached)
                    {
                        yield break;
                    }
                }

                if (request.Policy.Strategy == PaginationStrategy.None || newItems == 0)
                {
                    state.Reason = PaginationTerminationReason.Completed;
                    yield break;
                }

                NextPage next;
                try
                {
                    next = strategy.ResolveNext(new PageContext(content!.FinalUrl, content.RequestedUrl, content.Body, pageNumber, page.Length, request.Plan.Pagination, previousCursor));
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    next = NextPage.Failed("The next page could not be resolved.");
                }

                if (next.Kind == NextPageKind.End)
                {
                    state.Reason = PaginationTerminationReason.Completed;
                    yield break;
                }

                if (next.Kind == NextPageKind.Failed)
                {
                    state.Reason = PaginationTerminationReason.PageFailed;
                    if (next.Code == "SNR-PAG-003")
                    {
                        state.StatusOverride = ScrapeStatus.PlanInvalid;
                    }

                    state.Diagnostics.Add(new ScrapeDiagnostic(next.Code ?? "SNR-PAG-001", DiagnosticSeverity.Error, next.Message ?? "The next page could not be resolved."));
                    yield break;
                }

                if (next.Kind == NextPageKind.Loop || (next.Cursor is { } cursor && !cursors.Add(cursor)))
                {
                    state.Reason = PaginationTerminationReason.LoopDetected;
                    state.Diagnostics.Add(new ScrapeDiagnostic("SNR-PAG-002", DiagnosticSeverity.Warning, "Pagination repeated a previous cursor."));
                    yield break;
                }

                if (next.Url is null || !next.Url.IsAbsoluteUri || next.Url.Scheme is not ("http" or "https"))
                {
                    state.Reason = PaginationTerminationReason.PageFailed;
                    state.Diagnostics.Add(new ScrapeDiagnostic("SNR-PAG-001", DiagnosticSeverity.Error, "The next page URL is not an absolute HTTP URL."));
                    yield break;
                }

                // Page content is untrusted: following an off-origin link would hand the source identity to another host.
                if (!Uri.Compare(next.Url, request.StartUrl, UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase).Equals(0)
                    && !Uri.Compare(next.Url, content!.FinalUrl, UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase).Equals(0))
                {
                    state.Reason = PaginationTerminationReason.PageFailed;
                    state.Diagnostics.Add(new ScrapeDiagnostic("SNR-PAG-001", DiagnosticSeverity.Error, "The next page URL is outside the origin of the start URL."));
                    yield break;
                }

                if (state.PagesFetched >= validation.MaxPages)
                {
                    state.Reason = PaginationTerminationReason.PaginationCapReached;
                    state.Diagnostics.Add(new ScrapeDiagnostic("SNR-PAG-005", DiagnosticSeverity.Info, "Pagination stopped at the configured page cap."));
                    yield break;
                }

                previousCursor = next.Cursor;
                currentUrl = next.Url!;
                var delay = request.Policy.InterPageDelay;
                if (delay > TimeSpan.Zero)
                {
                    var jitter = Math.Clamp(_jitter(), 0, 1);
                    var ticks = (long)Math.Min(TimeSpan.MaxValue.Ticks, delay.Ticks * (0.8 + (0.4 * jitter)));
                    await Task.Delay(TimeSpan.FromTicks(ticks), _clock, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            Complete(request.RunId, state);
            _metrics.RecordPaginationRun(request.SourceId, state.Reason.ToString());
        }
    }

    private void Begin(string runId)
    {
        lock (_gate)
        {
            if (!_activeRuns.Add(runId))
            {
                throw new InvalidOperationException("A pagination run with this ID is already active.");
            }

            _summaries.Remove(runId);
            if (_summaryOrder.Contains(runId))
            {
                var retained = _summaryOrder.Where(id => id != runId).ToArray();
                _summaryOrder.Clear();
                foreach (var id in retained) _summaryOrder.Enqueue(id);
            }
        }
    }

    private void Publish(string runId, RunState state)
    {
        lock (_gate)
        {
            Store(runId, state.Snapshot());
        }
    }

    private void Complete(string runId, RunState state)
    {
        lock (_gate)
        {
            Store(runId, state.Snapshot());
            _activeRuns.Remove(runId);
        }
    }

    private void Store(string runId, PaginationSummary summary)
    {
        if (!_summaries.ContainsKey(runId))
        {
            // Active runs may exceed the capacity, but completed records are always bounded oldest-first.
            _summaryOrder.Enqueue(runId);
        }

        _summaries[runId] = summary;
        var skipped = new List<string>();
        while (_summaries.Count > _summaryCapacity && _summaryOrder.TryDequeue(out var oldest))
        {
            if (_activeRuns.Contains(oldest) && oldest != runId)
            {
                skipped.Add(oldest);
                continue;
            }

            if (oldest != runId || !_activeRuns.Contains(runId))
            {
                _summaries.Remove(oldest);
            }
            else
            {
                skipped.Add(oldest);
            }
        }

        if (skipped.Count > 0)
        {
            var rest = _summaryOrder.ToArray();
            _summaryOrder.Clear();
            foreach (var id in skipped.Concat(rest)) _summaryOrder.Enqueue(id);
        }
    }

    private sealed class RunState(bool callerRequested)
    {
        public int PagesFetched { get; set; }
        public int ItemsYielded { get; set; }
        public int ItemsDeduped { get; set; }
        public int ItemsExamined { get; set; }
        public int MissingKeys { get; set; }
        public PaginationTerminationReason Reason { get; set; } = PaginationTerminationReason.Cancelled;
        public ScrapeStatus? StatusOverride { get; set; }
        public List<PaginationPageTiming> PageTimings { get; } = [];
        public List<ScrapeDiagnostic> Diagnostics { get; } = [];

        public PaginationSummary Snapshot()
        {
            var diagnostics = Diagnostics.ToList();
            if (ItemsExamined > 0 && MissingKeys / (double)ItemsExamined > 0.2)
            {
                diagnostics.Add(new ScrapeDiagnostic("SNR-PAG-004", DiagnosticSeverity.Warning, "More than 20 percent of items lack an item key."));
            }

            var status = StatusOverride ?? Reason switch
            {
                PaginationTerminationReason.Completed => ScrapeStatus.Succeeded,
                PaginationTerminationReason.PaginationCapReached => ScrapeStatus.PaginationCapReached,
                PaginationTerminationReason.ItemCapReached when callerRequested => ScrapeStatus.Succeeded,
                PaginationTerminationReason.ItemCapReached or PaginationTerminationReason.LoopDetected or PaginationTerminationReason.PageFailed => ScrapeStatus.PartialPagination,
                _ => ScrapeStatus.Cancelled,
            };
            return new PaginationSummary(PagesFetched, ItemsYielded, ItemsDeduped, Reason, status, PageTimings.ToArray(), diagnostics.ToArray());
        }
    }
}







