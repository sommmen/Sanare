using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Unit.Browser;

public class BrowserLauncherTests
{
    [Theory]
    [InlineData(null, BrowserBackend.Auto)]
    [InlineData("", BrowserBackend.Auto)]
    [InlineData("auto", BrowserBackend.Auto)]
    [InlineData("CloakBrowser", BrowserBackend.CloakBrowser)]
    [InlineData("cloak", BrowserBackend.CloakBrowser)]
    [InlineData(" scrapling ", BrowserBackend.Scrapling)]
    public void ParseBackend_AcceptsKnownNamesCaseInsensitively(string? value, BrowserBackend expected) =>
        Assert.Equal(expected, BrowserLauncher.ParseBackend(value));

    [Fact]
    public void ParseBackend_RejectsUnknownNames() =>
        Assert.Throws<InvalidOperationException>(() => BrowserLauncher.ParseBackend("firefox"));
}
