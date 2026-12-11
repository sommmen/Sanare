using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Sanare.Core.Tests.Stealth;

internal sealed record PageResult(string Page, Uri Url, StealthOutcome Outcome, string Detail);

/// <summary>One backend's visits; <see cref="Skipped"/> holds why it did not run, with no pages.</summary>
internal sealed record BackendResult(string Backend, IReadOnlyDictionary<string, string> Pins, string? Skipped, IReadOnlyList<PageResult> Pages);

/// <summary>Writes a stealth run as the JSON the scheduled workflow compares between runs and as a Markdown summary.</summary>
internal static class StealthReport
{
    private const int MaxDetailLength = 200;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static string Json(DateTimeOffset date, IReadOnlyList<BackendResult> backends)
    {
        ArgumentNullException.ThrowIfNull(backends);
        return JsonSerializer.Serialize(
            new
            {
                date = date.ToString("O", CultureInfo.InvariantCulture),
                backends = backends.Select(backend => new
                {
                    name = backend.Backend,
                    pins = backend.Pins,
                    skipped = backend.Skipped,
                    pages = backend.Pages.Select(page => new
                    {
                        id = page.Page,
                        url = page.Url.ToString(),
                        verdict = Verdict(page.Outcome),
                        detail = Brief(page.Detail),
                    }),
                }),
            },
            Indented);
    }

    public static string Markdown(DateTimeOffset date, IReadOnlyList<BackendResult> backends)
    {
        ArgumentNullException.ThrowIfNull(backends);
        var ran = backends.Where(backend => backend.Skipped is null).ToList();
        var pages = backends.SelectMany(backend => backend.Pages.Select(page => page.Page)).Distinct(StringComparer.Ordinal).ToList();
        var text = new StringBuilder();
        text.Append("# Stealth regression checks\n\n")
            .Append(CultureInfo.InvariantCulture, $"Run on {date.ToString("u", CultureInfo.InvariantCulture)}. ")
            .Append("`unreadable` means the page changed or was throttled, not that stealth failed.\n\n")
            .Append("| Page | ").AppendJoin(" | ", backends.Select(backend => backend.Backend)).Append(" |\n")
            .Append("| --- |").Append(string.Concat(backends.Select(_ => " --- |"))).Append('\n');
        foreach (var page in pages)
        {
            text.Append("| ").Append(page).Append(" | ")
                .AppendJoin(" | ", backends.Select(backend => backend.Skipped is not null
                    ? "skipped"
                    : backend.Pages.FirstOrDefault(result => result.Page == page) is { } result ? Label(result.Outcome) : "-"))
                .Append(" |\n");
        }

        foreach (var backend in backends)
        {
            text.Append(CultureInfo.InvariantCulture, $"\n## {backend.Backend}\n\n");
            if (backend.Skipped is not null)
            {
                text.Append(CultureInfo.InvariantCulture, $"Skipped: {backend.Skipped}\n");
                continue;
            }

            text.Append(CultureInfo.InvariantCulture, $"- pins: {(backend.Pins.Count == 0 ? "none" : string.Join(", ", backend.Pins.Select(pin => $"{pin.Key} {pin.Value}")))}\n");
            foreach (var page in backend.Pages)
            {
                text.Append(CultureInfo.InvariantCulture, $"- {page.Page}: {Label(page.Outcome)}, {Brief(page.Detail)}\n");
            }
        }

        return ran.Count == 0 ? text.Append("\nNo backend ran.\n").ToString() : text.ToString();
    }

    public static string Verdict(StealthOutcome outcome) => outcome switch
    {
        StealthOutcome.Pass => "pass",
        StealthOutcome.Fail => "fail",
        _ => "unreadable",
    };

    // A detail can quote a multi-line Playwright error, which would break a Markdown list item.
    private static string Brief(string detail)
    {
        var line = string.Join(" ", detail.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= MaxDetailLength ? line : line[..MaxDetailLength] + "...";
    }

    private static string Label(StealthOutcome outcome) => outcome == StealthOutcome.Fail ? "FAIL" : Verdict(outcome);
}
