using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Unit.Browser;

public class BrowserLauncherTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" Auto ")]
    public void ParseOrder_DefaultsToCloakBrowserThenScraplingThenCamoufox(string? value) =>
        Assert.Equal([BrowserBackend.CloakBrowser, BrowserBackend.Scrapling, BrowserBackend.Camoufox], BrowserLauncher.ParseOrder(value));

    [Fact]
    public void ParseOrder_KeepsTheGivenOrderCaseInsensitivelyAndDropsDuplicates() =>
        Assert.Equal(
            [BrowserBackend.Camoufox, BrowserBackend.External, BrowserBackend.CloakBrowser],
            BrowserLauncher.ParseOrder("Camoufox, external ,cloak,camoufox"));

    [Fact]
    public void ParseOrder_RejectsUnknownNames() =>
        Assert.Throws<InvalidOperationException>(() => BrowserLauncher.ParseOrder("scrapling,firefox"));

    [Fact]
    public async Task LaunchAsync_SkipsUnconfiguredBackendsAndReportsEachOne()
    {
        var license = Environment.GetEnvironmentVariable(BrowserLauncher.CloakBrowserLicenseVariable);
        var endpoint = Environment.GetEnvironmentVariable(ExternalBrowserSession.EndpointVariable);
        Assert.SkipWhen(!string.IsNullOrEmpty(license) || !string.IsNullOrEmpty(endpoint), "A CloakBrowser key or external endpoint is configured.");

        var failure = await Assert.ThrowsAsync<AggregateException>(() => BrowserLauncher.LaunchAsync(
            [BrowserBackend.CloakBrowser, BrowserBackend.External], cancellationToken: TestContext.Current.CancellationToken));

        Assert.Collection(
            failure.InnerExceptions,
            e => Assert.Contains(BrowserLauncher.CloakBrowserLicenseVariable, e.Message, StringComparison.Ordinal),
            e => Assert.Contains(ExternalBrowserSession.EndpointVariable, e.Message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task LaunchAsync_UsesTheExternalEndpointWhenConfigured()
    {
        var previous = Environment.GetEnvironmentVariable(ExternalBrowserSession.EndpointVariable);
        Environment.SetEnvironmentVariable(ExternalBrowserSession.EndpointVariable, "9260");
        try
        {
            await using var browser = await BrowserLauncher.LaunchAsync(
                [BrowserBackend.External], cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(new Uri("http://127.0.0.1:9260"), browser.Endpoint);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ExternalBrowserSession.EndpointVariable, previous);
        }
    }
}
