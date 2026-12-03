using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Unit.Browser;

public class ScraplingBrowserSessionTests
{
    [Theory]
    [InlineData("41235\n/devtools/browser/abc", 41235)]
    [InlineData("9222\r\n/devtools/browser/abc\r\n", 9222)]
    [InlineData("  9222  ", 9222)]
    public void ParseActivePort_ReadsThePortFromTheFirstLine(string contents, int expected) =>
        Assert.Equal(expected, ScraplingBrowserSession.ParseActivePort(contents));

    [Theory]
    [InlineData("")]
    [InlineData("\n/devtools/browser/abc")]
    [InlineData("0\n")]
    [InlineData("70000\n")]
    [InlineData("port")]
    public void ParseActivePort_RejectsIncompleteOrInvalidContents(string contents) =>
        Assert.Null(ScraplingBrowserSession.ParseActivePort(contents));

    [Fact]
    public void BuildArguments_OpensDevToolsOnAnOsChosenLoopbackPortWithAnIsolatedProfile()
    {
        var args = ScraplingBrowserSession.BuildArguments("/tmp/profile", headless: true);

        Assert.Contains("--remote-debugging-port=0", args);
        Assert.Contains("--remote-debugging-address=127.0.0.1", args);
        Assert.Contains("--user-data-dir=/tmp/profile", args);
        Assert.Contains("--headless", args);
        Assert.Contains("--disable-blink-features=AutomationControlled", args);
        Assert.DoesNotContain("--enable-automation", args);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BuildArguments_DisablesTheSandboxOnlyWhenAskedTo(bool disableSandbox) =>
        Assert.Equal(disableSandbox, ScraplingBrowserSession.BuildArguments("/tmp/profile", headless: true, disableSandbox).Contains("--no-sandbox"));

    [Fact]
    public void BuildArguments_OmitsHeadlessForAHeadedBrowser() =>
        Assert.DoesNotContain("--headless", ScraplingBrowserSession.BuildArguments("/tmp/profile", headless: false));
}
