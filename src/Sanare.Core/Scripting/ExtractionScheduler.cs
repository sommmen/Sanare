using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Sanare.Core.Scripting;

/// <summary>One scheduled pass over a set of pages.</summary>
/// <param name="Number">Which pass this is, starting at 1.</param>
/// <param name="StartedAt">When the pass started.</param>
/// <param name="Results">One result per page, in the order the pages were given.</param>
public sealed record ExtractionRun(int Number, DateTimeOffset StartedAt, IReadOnlyList<BatchExtractionResult> Results)
{
    /// <summary>Gets how many pages were extracted.</summary>
    public int Succeeded => Results.Count(result => result.Succeeded);

    /// <summary>Gets how many pages could not be extracted.</summary>
    public int Failed => Results.Count - Succeeded;

    /// <summary>Gets the health of the scripts this pass used and how it changed since the previous pass; <see cref="ExtractionRunHealth.Empty"/> when built elsewhere.</summary>
    public ExtractionRunHealth Health { get; init; } = ExtractionRunHealth.Empty;
}

/// <summary>
/// Re-extracts a set of pages on a fixed interval, on top of <see cref="ScriptedExtractor.ExtractBatchAsync"/>.
/// Stored scripts make a pass cost no model tokens; a page whose script broke is repaired as usual.
/// </summary>
public sealed class ExtractionScheduler
{
    private readonly Func<IReadOnlyList<Uri>, JsonElement, string?, CancellationToken, Task<IReadOnlyList<BatchExtractionResult>>> _extractBatch;
    private readonly TimeProvider _time;

    /// <summary>Initializes a new instance of the <see cref="ExtractionScheduler"/> class.</summary>
    /// <param name="extractor">Extracts each pass.</param>
    /// <param name="timeProvider">The clock; the system clock when omitted.</param>
    public ExtractionScheduler(ScriptedExtractor extractor, TimeProvider? timeProvider = null)
        : this(Bind(extractor), timeProvider)
    {
    }

    internal ExtractionScheduler(
        Func<IReadOnlyList<Uri>, JsonElement, string?, CancellationToken, Task<IReadOnlyList<BatchExtractionResult>>> extractBatch,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(extractBatch);
        _extractBatch = extractBatch;
        _time = timeProvider ?? TimeProvider.System;
    }

    private static Func<IReadOnlyList<Uri>, JsonElement, string?, CancellationToken, Task<IReadOnlyList<BatchExtractionResult>>> Bind(ScriptedExtractor extractor)
    {
        ArgumentNullException.ThrowIfNull(extractor);
        return extractor.ExtractBatchAsync;
    }

    /// <summary>Extracts <paramref name="urls"/> now and again every <paramref name="interval"/>, yielding each pass as it finishes.</summary>
    /// <param name="urls">The pages to extract on every pass.</param>
    /// <param name="schema">The JSON Schema of the data to extract.</param>
    /// <param name="interval">The time from the start of one pass to the start of the next. A pass that outlasts it is followed by the next at once, without making up the passes it missed.</param>
    /// <param name="maxRuns">How many passes to run before the sequence ends, so a schedule is always bounded.</param>
    /// <param name="template">The page template whose script the pages share. See <see cref="ScriptedExtractor.ExtractBatchAsync"/>.</param>
    /// <param name="cancellationToken">Stops the schedule, whether it is waiting or extracting; the enumeration then throws <see cref="OperationCanceledException"/>.</param>
    /// <remarks>
    /// The next pass starts only when the caller asks for it, so a slow consumer delays the schedule instead of piling up passes.
    /// A page whose script broke is reported in its pass; any other exception ends the schedule.
    /// </remarks>
    public IAsyncEnumerable<ExtractionRun> RunAsync(
        IEnumerable<Uri> urls,
        JsonElement schema,
        TimeSpan interval,
        int maxRuns,
        string? template = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(urls);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRuns, 1);
        var pages = urls.ToList();
        ArgumentOutOfRangeException.ThrowIfZero(pages.Count, nameof(urls));
        return RunCoreAsync(pages, schema, interval, maxRuns, template, cancellationToken);
    }

    private async IAsyncEnumerable<ExtractionRun> RunCoreAsync(
        List<Uri> pages,
        JsonElement schema,
        TimeSpan interval,
        int maxRuns,
        string? template,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ExtractionRunHealth? previous = null;
        for (var number = 1; number <= maxRuns; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startedAt = _time.GetUtcNow();
            var startTimestamp = _time.GetTimestamp();
            var results = await _extractBatch(pages, schema, template, cancellationToken).ConfigureAwait(false);
            var health = ExtractionRunHealth.From(results, previous);
            previous = health with
            {
                Scripts = [.. health.Scripts, .. (previous?.Scripts ?? []).Where(old => health.Scripts.All(script => script.Script != old.Script))],
            };
            yield return new ExtractionRun(number, startedAt, results) { Health = health };

            if (number < maxRuns)
            {
                var wait = interval - _time.GetElapsedTime(startTimestamp);
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, _time, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }
}
