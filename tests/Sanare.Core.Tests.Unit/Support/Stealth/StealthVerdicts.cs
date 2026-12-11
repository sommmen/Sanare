using System.Text.RegularExpressions;

namespace Sanare.Core.Tests.Stealth;

/// <summary>What a stealth check made of a page. <see cref="Unreadable"/> is a changed layout or a throttled visit, never a stealth failure.</summary>
public enum StealthOutcome
{
    Pass,
    Fail,
    Unreadable,
}

internal sealed record PageVerdict(StealthOutcome Outcome, string Detail);

/// <summary>What a visit left behind: the rendered page.</summary>
internal sealed record PageSnapshot(string Title, string Text, string Html);

internal sealed record StealthPage(string Id, Uri Url, int SettleMilliseconds, Func<PageSnapshot, PageVerdict> Judge);

/// <summary>
/// Judges the public fingerprint and antibot pages. Every parser answers <see cref="StealthOutcome.Unreadable"/> when the
/// page does not look the way it was written for, so a redesigned page is reported as such and not as a stealth regression.
/// </summary>
internal static partial class StealthVerdicts
{
    private const int MinimumSannysoftRows = 5;

    public static IReadOnlyList<StealthPage> Pages { get; } =
    [
        new("sannysoft", new Uri("https://bot.sannysoft.com/"), 6000, Sannysoft),
        new("browserscan", new Uri("https://www.browserscan.net/bot-detection"), 6000, BrowserScan),
        new("cloudflare-challenge", new Uri("https://www.scrapingcourse.com/cloudflare-challenge"), 2000, snapshot => ProtectedContent(snapshot, "Cloudflare")),
        new("antibot-challenge", new Uri("https://www.scrapingcourse.com/antibot-challenge"), 2000, snapshot => ProtectedContent(snapshot, "antibot")),
    ];

    /// <summary>Passes when no row of the Sannysoft result tables is marked failed.</summary>
    public static PageVerdict Sannysoft(PageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var rows = SannysoftRow().Matches(snapshot.Html)
            .Select(match => (Name: Text(match.Groups["name"].Value), State: match.Groups["state"].Value.ToLowerInvariant()))
            .ToList();
        if (rows.Count < MinimumSannysoftRows)
        {
            return Unreadable($"found {rows.Count} result rows, expected at least {MinimumSannysoftRows}");
        }

        var failed = rows.Where(row => row.State == "failed").Select(row => row.Name).ToList();
        return failed.Count == 0
            ? new PageVerdict(StealthOutcome.Pass, $"{rows.Count} rows, none failed")
            : new PageVerdict(StealthOutcome.Fail, $"{failed.Count} of {rows.Count} rows failed: {string.Join(", ", failed)}");
    }

    /// <summary>Fails when BrowserScan's verdict reads "Robot" and passes when it reads "Normal".</summary>
    public static PageVerdict BrowserScan(PageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var verdict = BrowserScanVerdict().Match(snapshot.Text);
        if (!verdict.Success)
        {
            return Unreadable("no 'Test Results' verdict on the page");
        }

        var word = verdict.Groups["verdict"].Value;
        return word.ToLowerInvariant() switch
        {
            "robot" => new PageVerdict(StealthOutcome.Fail, "BrowserScan reports Robot"),
            "normal" => new PageVerdict(StealthOutcome.Pass, "BrowserScan reports Normal"),
            _ => Unreadable($"unknown BrowserScan verdict '{word}'"),
        };
    }

    /// <summary>Passes when a ScrapingCourse demo shows its protected content and fails while it still shows its challenge.</summary>
    public static PageVerdict ProtectedContent(PageSnapshot snapshot, string challenge)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (BypassedMessage().IsMatch(snapshot.Text))
        {
            return new PageVerdict(StealthOutcome.Pass, $"the {challenge} demo shows its protected content");
        }

        return ChallengeWording().IsMatch(snapshot.Title) || ChallengeWording().IsMatch(snapshot.Text)
            ? new PageVerdict(StealthOutcome.Fail, $"the {challenge} challenge is still shown")
            : Unreadable($"neither the {challenge} demo's content nor its challenge was found");
    }

    /// <summary>
    /// Judges a visit the script runner ended as blocked: a challenge page or a 403 is a stealth failure, while a 429 or a
    /// 5xx only says the site is busy.
    /// </summary>
    public static PageVerdict Blocked(bool challenged, string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return challenged || message.Contains("answered 403", StringComparison.Ordinal)
            ? new PageVerdict(StealthOutcome.Fail, "blocked by the site")
            : Unreadable($"the site is throttling or failing: {message}");
    }

    public static PageVerdict Unreadable(string detail) => new(StealthOutcome.Unreadable, detail);

    private static string Text(string html) => Whitespace().Replace(Tags().Replace(html, " "), " ").Trim();

    [GeneratedRegex(@"<tr>\s*<td[^>]*>(?<name>(?:(?!</td>).)*)</td>\s*<td class=""(?<state>passed|failed|warn)[^""]*""", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 2000)]
    private static partial Regex SannysoftRow();

    [GeneratedRegex(@"Test Results:\s*(?<verdict>[A-Za-z]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BrowserScanVerdict();

    [GeneratedRegex(@"You bypassed the .{0,40}challenge", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BypassedMessage();

    [GeneratedRegex(@"Just a moment|Performing security verification|verifies? you are not a bot|Checking your browser", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ChallengeWording();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Whitespace();
}
