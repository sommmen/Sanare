using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sanare.Core.Scripting;
using Sanare.Core.Throttling;

namespace Sanare.Sample.Commands;

internal static partial class CatalogCommand
{
    private static readonly RateLimitOptions DefaultLimits = RateLimitOptions.Default with
    {
        MinDelay = TimeSpan.FromSeconds(3),
        Jitter = TimeSpan.FromSeconds(2),
        BackoffBase = TimeSpan.FromSeconds(10),
        MaxRetries = 3,
    };

    public static readonly SampleCommand Command = new(
        "catalog",
        "Collect every entry of a tablet lister, visit each product page and cross-check the prices; Lenovo NL or Honor Benelux, one schema.",
        $"""
        catalog [url] [--vendor <lenovo|honor>] [--max-items <n>] [--expect-count <n>] [--tolerance <n>] [--concurrency <n>] [--detail-template <pattern>] [--out <file.json>] [common options]
          url                the lister, default the vendor's own: {TabletVendor.Lenovo.ListerUrl} or {TabletVendor.Honor.ListerUrl}
          --vendor           the shop to walk, lenovo (default) or honor; both fill the same TabletListing and TabletDetail types, each with its own locale and page instructions
          --max-items        visit at most this many product pages; the lister is always collected in full
          --expect-count     fail when the lister yields a different number of entries (outside --tolerance); without it the count is only reported
          --tolerance        entries the count may differ from --expect-count, default 5
          --concurrency      product pages extracted at once, default 1; per-host pacing still spaces their page loads
          --detail-template  template the product pages share one script under, default the vendor's own: {TabletVendor.Lenovo.DetailTemplate} or {TabletVendor.Honor.DetailTemplate}
          --out              also write every entry with its product page data and mismatches to a JSON file
        Defaults for this command: --min-delay {DefaultLimits.MinDelay.TotalSeconds}, --jitter {DefaultLimits.Jitter.TotalSeconds}, --backoff {DefaultLimits.BackoffBase.TotalSeconds} and --max-retries {DefaultLimits.MaxRetries}, slower and more patient than the library's, so a full run stays unblocked.
        --backoff, --max-backoff and --max-retries are common options: a block (429, 403, 5xx or a challenge page) pauses the host for --backoff seconds, doubling per block, and a page is retried --max-retries times before the run stops.
        Browser identity: the stealth backend supplies a real user agent and fingerprint, which the sample leaves alone; the
        scripts set Accept-Language nl-NL and a 1366x768 viewport and scroll in steps with pauses (see TabletVendor.cs).
        The live site changes, so this command is not part of CI.
        """,
        ["--vendor", "--max-items", "--expect-count", "--tolerance", "--concurrency", "--detail-template", "--out", .. CommandLine.CommonValues],
        CommandLine.CommonFlags,
        RunAsync);

    private static async Task<int> RunAsync(CommandLine command, CancellationToken cancellationToken)
    {
        var vendor = TabletVendor.Find(command.Value("--vendor") ?? TabletVendor.Lenovo.Key);
        var listerUrl = new Uri(command.Positionals.Count > 0 ? command.Positionals[0] : vendor.ListerUrl);
        var maxItems = command.Int("--max-items");
        var expectCount = command.Int("--expect-count");
        var tolerance = command.Int("--tolerance") ?? 5;
        var concurrency = command.Int("--concurrency") ?? 1;
        var detailTemplate = command.Value("--detail-template") ?? vendor.DetailTemplate;
        var output = command.Value("--out");
        if (concurrency < 1)
        {
            throw new UsageException("--concurrency must be at least 1.");
        }

        var limits = BrowserChoice.RateLimits(command, DefaultLimits)!;
        var limiter = new HostRateLimiter(limits);
        await using var runtime = await SampleRuntime.CreateAsync(command, limiter, cancellationToken);
        var allowRepair = !command.Flag("--no-repair");
        var run = new CatalogRun(runtime, limiter, limits.MaxRetries, allowRepair, vendor);
        Console.WriteLine($"Vendor: {vendor.Name}");
        Console.WriteLine(
            $"Pacing: one page load per host every {limits.MinDelay.TotalSeconds:0.#}s + up to {limits.Jitter.TotalSeconds:0.#}s jitter, " +
            $"backoff {limits.BackoffBase.TotalSeconds:0.#}s doubling to {limits.MaxBackoff.TotalSeconds:0.#}s, {limits.MaxRetries} retries per page, concurrency {concurrency}");

        var stopwatch = Stopwatch.StartNew();
        Console.WriteLine($"\nLister {listerUrl}");
        var listing = await run.ExtractAsync<TabletListing>(listerUrl, vendor.ListingSchema(), template: null, cancellationToken);
        if (listing is null)
        {
            return run.Stop(stopwatch.Elapsed, "the lister could not be extracted");
        }

        var entries = Entries(listing.Data, listerUrl, detailTemplate, out var skipped);
        Console.WriteLine($"  {SampleRuntime.Describe(listing, runtime.Options)}");
        Console.WriteLine($"  found {entries.Count} entries" +
            (listing.Data.TotalResults is { } stated ? $"; the page states {stated} results" : "; the page states no total") +
            (skipped > 0 ? $"; skipped {skipped} without a product page link under {detailTemplate}" : string.Empty));
        if (expectCount is { } expected && Math.Abs(entries.Count - expected) > tolerance)
        {
            return run.Stop(stopwatch.Elapsed, $"found {entries.Count} entries, expected {expected} ± {tolerance}");
        }

        var visit = maxItems is { } cap ? entries.Take(cap).ToList() : entries;
        Console.WriteLine($"\nVisiting {visit.Count} product pages{(visit.Count < entries.Count ? $" (--max-items {maxItems})" : string.Empty)} (template: {detailTemplate})");
        var results = new CatalogItem?[visit.Count];
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Pages are visited one by one until one succeeds, so the shared script exists before the parallel phase and is authored once.
        var next = 0;
        while (next < visit.Count && !stop.IsCancellationRequested)
        {
            var visited = results[next] = await VisitAsync(run, visit[next], next + 1, visit.Count, detailTemplate, stop);
            next++;
            if (visited is not null)
            {
                break;
            }
        }

        if (next < visit.Count && !stop.IsCancellationRequested)
        {
            try
            {
                await Parallel.ForEachAsync(
                    Enumerable.Range(next, visit.Count - next),
                    new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = stop.Token },
                    async (index, _) => results[index] = await VisitAsync(run, visit[index], index + 1, visit.Count, detailTemplate, stop));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var items = results.OfType<CatalogItem>().ToList();
        var mismatches = items.SelectMany(item => item.Mismatches.Select(mismatch => (item.Entry, mismatch))).ToList();
        Console.WriteLine($"\nConsistency check of lister and product page prices: {mismatches.Count} mismatch{(mismatches.Count == 1 ? string.Empty : "es")}");
        foreach (var (entry, mismatch) in mismatches)
        {
            Console.WriteLine($"  {entry.Name} ({entry.ProductNumber ?? entry.Url.ToString()}): {mismatch.Field} lister '{mismatch.Lister ?? "none"}', product page '{mismatch.Detail ?? "none"}'");
        }

        if (output is not null)
        {
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(items, SampleJson.Options), CancellationToken.None);
            Console.WriteLine($"\nWrote {items.Count} entries to {Path.GetFullPath(output)}");
        }

        return run.Summarize(stopwatch.Elapsed, entries.Count, listing.Data.TotalResults, visit.Count, items, mismatches.Count);
    }

    private static async Task<CatalogItem?> VisitAsync(CatalogRun run, CatalogEntry entry, int number, int total, string template, CancellationTokenSource stop)
    {
        var detail = await run.ExtractAsync<TabletDetail>(entry.Url, run.Vendor.DetailSchema(), template, stop.Token);
        if (detail is null)
        {
            Console.WriteLine($"[{number}/{total}] {entry.Url}: failed");
            if (run.Blocked)
            {
                await stop.CancelAsync();
            }

            return null;
        }

        var mismatches = Compare(entry, detail.Data);
        Console.WriteLine($"[{number}/{total}] {detail.Data.Name ?? entry.Name}: {Price(detail.Data.DiscountedPrice)} " +
            $"({SampleRuntime.Describe(detail, run.Options)}){(mismatches.Count > 0 ? $", {mismatches.Count} mismatch{(mismatches.Count == 1 ? string.Empty : "es")}" : string.Empty)}");
        return new CatalogItem(entry, detail.Data, mismatches);
    }

    private static string Price(string? price) => string.IsNullOrWhiteSpace(price) ? "no price" : price.Trim();

    /// <summary>Reads the lister's entries, resolved to absolute product page URLs, de-duplicated and in page order.</summary>
    internal static List<CatalogEntry> Entries(TabletListing listing, Uri listerUrl, string template, out int skipped)
    {
        var entries = new List<CatalogEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        skipped = 0;
        foreach (var listed in listing.Entries ?? [])
        {
            if (string.IsNullOrWhiteSpace(listed.Url)
                || !Uri.TryCreate(listerUrl, listed.Url.Trim(), out var url)
                || url.Scheme is not ("http" or "https")
                || !MatchesTemplate(template, url))
            {
                skipped++;
                continue;
            }

            url = new Uri(url.GetLeftPart(UriPartial.Query));
            if (seen.Add(url.AbsoluteUri))
            {
                entries.Add(new CatalogEntry(listed.Name?.Trim(), url, listed.ProductNumber?.Trim(), listed.Price?.Trim(), listed.DiscountedPrice?.Trim(), listed.ShortDescription?.Trim()));
            }
        }

        return entries;
    }

    private static bool MatchesTemplate(string template, Uri url)
    {
        var candidate = $"{url.Host}{url.AbsolutePath}".TrimEnd('/');
        if (!template.Contains('*', StringComparison.Ordinal))
        {
            return candidate.Equals(template.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        }

        var pattern = "^" + Regex.Escape(template.Trim().TrimEnd('/'))
            .Replace(@"\*\*", ".*", StringComparison.Ordinal)
            .Replace(@"\*", "[^/]*", StringComparison.Ordinal) + "$";
        return Regex.IsMatch(candidate, pattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    }

    /// <summary>Compares the lister's and the product page's prices after normalising them to amounts, and the part numbers.</summary>
    internal static List<Mismatch> Compare(CatalogEntry entry, TabletDetail detail)
    {
        var mismatches = new List<Mismatch>();
        ComparePrice("price", entry.Price, detail.Price);
        ComparePrice("discounted price", entry.DiscountedPrice, detail.DiscountedPrice);
        if (!string.IsNullOrWhiteSpace(entry.ProductNumber) && !string.IsNullOrWhiteSpace(detail.ProductNumber)
            && !entry.ProductNumber.Equals(detail.ProductNumber.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            mismatches.Add(new Mismatch("product number", entry.ProductNumber, detail.ProductNumber.Trim()));
        }

        return mismatches;

        void ComparePrice(string field, string? lister, string? page)
        {
            if (ParsePrice(lister) != ParsePrice(page))
            {
                mismatches.Add(new Mismatch(field, lister?.Trim(), page?.Trim()));
            }
        }
    }

    /// <summary>Reads a price such as "€ 1.299,00", "€419,01" or "419.01" as an amount; <see langword="null"/> when there is none.</summary>
    internal static decimal? ParsePrice(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || PriceNumber().Match(text) is not { Success: true } match)
        {
            return null;
        }

        var number = match.Value.TrimEnd('.', ',');
        var comma = number.LastIndexOf(',');
        var dot = number.LastIndexOf('.');
        var decimals = Math.Max(comma, dot);
        if (decimals >= 0 && number.Length - decimals - 1 != 2)
        {
            decimals = -1;
        }

        var whole = decimals < 0 ? number : number[..decimals];
        var fraction = decimals < 0 ? "0" : number[(decimals + 1)..];
        whole = whole.Replace(".", string.Empty, StringComparison.Ordinal).Replace(",", string.Empty, StringComparison.Ordinal);
        return decimal.TryParse($"{whole}.{fraction}", NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) ? amount : null;
    }

    /// <summary>Describes why extracted data cannot be right, which is treated as a possible block page the library's challenge detector did not recognise; <see langword="null"/> when it is usable.</summary>
    internal static string? Problem(object data) => data switch
    {
        TabletListing { Entries: not { Count: > 0 }, TotalResults: not 0 } => "the lister yielded no entries although the page does not state zero results",
        _ => null,
    };

    [GeneratedRegex(@"\d[\d.,]*")]
    private static partial Regex PriceNumber();
}

/// <summary>One lister entry with its absolute product page URL.</summary>
internal sealed record CatalogEntry(string? Name, Uri Url, string? ProductNumber, string? Price, string? DiscountedPrice, string? ShortDescription);

/// <summary>A field whose lister and product page values differ.</summary>
internal sealed record Mismatch(string Field, string? Lister, string? Detail);

/// <summary>A lister entry joined with its product page.</summary>
internal sealed record CatalogItem(CatalogEntry Entry, TabletDetail Detail, IReadOnlyList<Mismatch> Mismatches);

/// <summary>
/// Extracts pages with retries after a block. The library's <see cref="HostRateLimiter"/> counts the page loads, blocks and
/// retries, including the loads an agent makes while it writes or repairs a script; the run only adds what the library cannot know.
/// </summary>
internal sealed class CatalogRun(SampleRuntime runtime, HostRateLimiter limiter, int maxRetries, bool allowRepair, TabletVendor vendor)
{
    // A block page would otherwise look like a changed page and cost a model call to "repair", so repair runs only after a non-block failure.
    private readonly ScriptedExtractor _noRepair = runtime.CreateExtractor(repair: false);
    private readonly ScriptedExtractor _repairing = runtime.CreateExtractor(repair: true);
    private int _failed;
    private int _authored;
    private int _repaired;
    private string? _blockedReason;

    public Core.Agents.OmniRouteOptions Options => runtime.Options;

    public TabletVendor Vendor => vendor;

    public bool Blocked => _blockedReason is not null;

    /// <summary>
    /// Extracts <typeparamref name="T"/> from <paramref name="url"/> against <paramref name="schema"/>. A 429, 403 or 5xx answer, a challenge page the
    /// library's detector recognises, or data that <see cref="CatalogCommand.Problem"/> finds unusable, pauses the host
    /// and is retried after the backoff up to the retry limit; any other failure gets one more attempt on which the agent may repair the script.
    /// </summary>
    /// <returns>The extraction, or <see langword="null"/> when every attempt failed; <see cref="Blocked"/> says whether a block caused it.</returns>
    public async Task<ScriptedExtraction<T>?> ExtractAsync<T>(Uri url, JsonElement schema, string? template, CancellationToken cancellationToken)
        where T : class
    {
        var blocks = 0;
        var repairUsed = false;
        var repair = false;
        for (var attempt = 0; ; attempt++)
        {
            if (attempt > 0)
            {
                limiter.RecordRetry(url);
                await limiter.WaitForCooldownAsync(url, cancellationToken).ConfigureAwait(false);
            }

            string failure;
            var blocked = false;
            var extractor = repair ? _repairing : _noRepair;
            repair = false;
            try
            {
                var extraction = Typed<T>(await extractor.ExtractAsync(url, schema, template, cancellationToken).ConfigureAwait(false));
                Count(extraction.Source);
                if (CatalogCommand.Problem(extraction.Data) is { } problem)
                {
                    limiter.RecordChallenge(url);
                    blocked = true;
                    failure = problem;
                }
                else
                {
                    return extraction;
                }
            }
            catch (ScriptBrokenException exception) when (exception.Failure == ScriptFailure.Throttled)
            {
                blocked = true;
                failure = exception.Message;
            }
            catch (Exception exception) when (exception is ScriptBrokenException or ScriptAuthoringException or JsonException)
            {
                failure = $"{exception.GetType().Name}: {exception.Message}";
            }

            Console.WriteLine($"  attempt {attempt + 1} on {url} failed: {failure}");
            if (blocked && ++blocks <= maxRetries)
            {
                continue;
            }

            if (!blocked && !repairUsed && allowRepair)
            {
                repair = repairUsed = true;
                continue;
            }

            Interlocked.Increment(ref _failed);
            if (blocked)
            {
                _blockedReason ??= $"{url} was still blocked after {maxRetries} retries: {failure}";
            }

            return null;
        }
    }

    private static ScriptedExtraction<T> Typed<T>(ScriptedExtraction<JsonElement> extraction) =>
        new(
            extraction.Data.Deserialize<T>(Core.Extraction.SchemaJson.Options) ?? throw new JsonException($"The extracted data could not be read as {typeof(T).Name}."),
            extraction.Source,
            extraction.Script,
            extraction.Breakage,
            extraction.Usage)
        {
            Quality = extraction.Quality,
            Health = extraction.Health,
            Backend = extraction.Backend,
        };

    private void Count(ExtractionSource source)
    {
        if (source == ExtractionSource.Authored)
        {
            Interlocked.Increment(ref _authored);
        }
        else if (source == ExtractionSource.Repaired)
        {
            Interlocked.Increment(ref _repaired);
        }
    }

    public int Stop(TimeSpan elapsed, string reason)
    {
        Console.Error.WriteLine($"\nStopped: {reason}.");
        PrintCounters(elapsed);
        return 1;
    }

    public int Summarize(TimeSpan elapsed, int found, int? stated, int visited, IReadOnlyList<CatalogItem> items, int mismatches)
    {
        Console.WriteLine("\nRun summary");
        Console.WriteLine($"  items found:      {found} on the lister{(stated is { } total ? $" (page states {total})" : string.Empty)}");
        Console.WriteLine($"  product pages:    {items.Count} of {visited} extracted, {_failed} failed");
        Console.WriteLine($"  price mismatches: {mismatches}");
        PrintCounters(elapsed);
        if (_blockedReason is { } reason)
        {
            Console.Error.WriteLine($"\nStopped early because the site kept blocking: {reason}. Raise --min-delay or --backoff and try again later.");
        }

        return items.Count == visited && _blockedReason is null ? 0 : 1;
    }

    private void PrintCounters(TimeSpan elapsed)
    {
        var statistics = limiter.GetTotalStatistics();
        var throttled = statistics.ThrottleResponses.Values.Sum();
        var statuses = string.Join(", ", statistics.ThrottleResponses.OrderBy(pair => pair.Key).Select(pair => $"{pair.Value}x {pair.Key}"));
        Console.WriteLine($"  page loads:       {statistics.Requests} ({_authored} scripts authored, {_repaired} repaired)");
        Console.WriteLine($"  blocks:           {statistics.Blocks} ({throttled} answered 429, 403 or 5xx{(statuses.Length > 0 ? $": {statuses}" : string.Empty)}; {statistics.Challenges} challenge pages)");
        Console.WriteLine($"  pauses:           {statistics.Pauses}");
        Console.WriteLine($"  retries:          {statistics.Retries}");
        Console.WriteLine($"  duration:         {elapsed:hh\\:mm\\:ss}");
    }
}

internal static class SampleJson
{
    public static JsonSerializerOptions Options { get; } = new(Core.Extraction.SchemaJson.Options)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
