using System.Text.Json;
using Sanare.Core.Tests.Stealth;

namespace Sanare.Core.Tests.Unit.Stealth;

public class StealthVerdictsTests
{
    private const string Header = "<table><tr><th>Test Name</th><th>Result</th></tr>";

    private static string SannysoftRows(params string[] states) =>
        Header + string.Concat(states.Select((state, index) =>
            $"""<tr><td>Row {index} <span class="age">(New)</span></td><td class="{state} result" id="r{index}">value</td></tr>""")) + "</table>";

    private static PageSnapshot Page(string text = "", string html = "", string title = "") => new(title, text, html);

    [Fact]
    public void Sannysoft_PassesWhenNoRowFailed()
    {
        var verdict = StealthVerdicts.Sannysoft(Page(html: SannysoftRows("passed", "passed", "warn", "passed", "passed", "passed")));

        Assert.Equal(StealthOutcome.Pass, verdict.Outcome);
    }

    [Fact]
    public void Sannysoft_FailsNamingTheFailedRows()
    {
        var verdict = StealthVerdicts.Sannysoft(Page(html: SannysoftRows("passed", "failed", "passed", "passed", "failed")));

        Assert.Equal(StealthOutcome.Fail, verdict.Outcome);
        Assert.Contains("Row 1", verdict.Detail, StringComparison.Ordinal);
        Assert.Contains("Row 4", verdict.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html><body><p>Intoli bot test moved</p></body></html>")]
    public void Sannysoft_ReportsAChangedLayoutAsUnreadable(string html) =>
        Assert.Equal(StealthOutcome.Unreadable, StealthVerdicts.Sannysoft(Page(html: html)).Outcome);

    [Fact]
    public void Sannysoft_ReportsTooFewRowsAsUnreadableEvenWhenOneFailed() =>
        Assert.Equal(StealthOutcome.Unreadable, StealthVerdicts.Sannysoft(Page(html: SannysoftRows("failed", "passed"))).Outcome);

    [Theory]
    [InlineData("Home > Bot Detection\nTest Results: Normal\nWebdriver", StealthOutcome.Pass)]
    [InlineData("Home > Bot Detection\nTest Results:\nRobot\nWebdriver", StealthOutcome.Fail)]
    [InlineData("Home > Bot Detection\nTest Results: Suspicious", StealthOutcome.Unreadable)]
    [InlineData("Home > Bot Detection\nBrowser bot detection guide", StealthOutcome.Unreadable)]
    public void BrowserScan_ReadsTheVerdictWord(string text, StealthOutcome expected) =>
        Assert.Equal(expected, StealthVerdicts.BrowserScan(Page(text)).Outcome);

    [Theory]
    [InlineData("You bypassed the Cloudflare challenge! :D", "Cloudflare Challenge", StealthOutcome.Pass)]
    [InlineData("Performing security verification\nThis website uses a security service to protect against malicious bots.", "Just a moment...", StealthOutcome.Fail)]
    [InlineData("", "Just a moment...", StealthOutcome.Fail)]
    [InlineData("Welcome to a redesigned demo", "Demo", StealthOutcome.Unreadable)]
    public void ProtectedContent_PassesOnlyOnTheProtectedContent(string text, string title, StealthOutcome expected) =>
        Assert.Equal(expected, StealthVerdicts.ProtectedContent(Page(text, title: title), "Cloudflare").Outcome);

    [Theory]
    [InlineData(true, "The site answered 200 but served a challenge page", StealthOutcome.Fail)]
    [InlineData(false, "The site answered 403 for https://example.test/", StealthOutcome.Fail)]
    [InlineData(false, "The site answered 429 for https://example.test/", StealthOutcome.Unreadable)]
    [InlineData(false, "The site answered 503 for https://example.test/", StealthOutcome.Unreadable)]
    public void Blocked_CountsAChallengeOrA403AsAFailureAndAThrottleAsUnreadable(bool challenged, string message, StealthOutcome expected) =>
        Assert.Equal(expected, StealthVerdicts.Blocked(challenged, message).Outcome);

    [Fact]
    public void Pages_ListTheFourPublicPagesOnce()
    {
        Assert.Equal(["sannysoft", "browserscan", "cloudflare-challenge", "antibot-challenge"], StealthVerdicts.Pages.Select(page => page.Id));
        Assert.All(StealthVerdicts.Pages, page => Assert.Equal("https", page.Url.Scheme));
    }

    [Fact]
    public void Report_WritesTheJsonThePreviousRunIsComparedWithAndAMarkdownSummary()
    {
        var date = new DateTimeOffset(2026, 12, 11, 5, 0, 0, TimeSpan.Zero);
        var url = new Uri("https://bot.sannysoft.com/");
        BackendResult[] backends =
        [
            new("scrapling", new Dictionary<string, string> { ["scrapling"] = "0.5.2" }, null, [new("sannysoft", url, StealthOutcome.Fail, "1 of 6 rows failed: Row 1"), new("browserscan", url, StealthOutcome.Unreadable, "Timeout\nCall log:\n  - navigating")]),
            new("camoufox", new Dictionary<string, string>(), "Camoufox is not installed.", []),
        ];

        using var json = JsonDocument.Parse(StealthReport.Json(date, backends));
        var first = json.RootElement.GetProperty("backends")[0];
        var markdown = StealthReport.Markdown(date, backends);

        Assert.Equal("scrapling", first.GetProperty("name").GetString());
        Assert.Equal("0.5.2", first.GetProperty("pins").GetProperty("scrapling").GetString());
        Assert.Equal("fail", first.GetProperty("pages")[0].GetProperty("verdict").GetString());
        Assert.Equal("Camoufox is not installed.", json.RootElement.GetProperty("backends")[1].GetProperty("skipped").GetString());
        Assert.Contains("| sannysoft | FAIL | skipped |", markdown, StringComparison.Ordinal);
        Assert.Contains("1 of 6 rows failed", markdown, StringComparison.Ordinal);
        Assert.Contains("- browserscan: unreadable, Timeout Call log: - navigating", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void Pins_ReadTheVersionsOutOfTheCommittedManifests()
    {
        Assert.Equal("0.5.2", StealthPins.FromRequirements("# lock\nscrapling[fetchers]==0.5.2 ; python_version >= '3.10'\npatchright==1.64.4\n", "scrapling"));
        Assert.Equal("1.64.4", StealthPins.FromRequirements("scrapling==0.5.2\npatchright==1.64.4\n", "patchright"));
        Assert.Null(StealthPins.FromRequirements("scrapling==0.5.2\n", "camoufox"));
        Assert.Equal("0.8.0", StealthPins.FromPackageProps("""<PackageVersion Include="CloakBrowser" Version="0.8.0" />""", "CloakBrowser"));
        Assert.Null(StealthPins.FromPackageProps("""<PackageVersion Include="Other" Version="1.0.0" />""", "CloakBrowser"));
    }
}
