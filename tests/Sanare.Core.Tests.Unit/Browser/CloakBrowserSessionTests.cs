using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Unit.Browser;

public class CloakBrowserSessionTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("158.0.8127.36.1")]
    [InlineData(" 158.0.8127.36.1 ")]
    [InlineData("158.0.8127.36")]
    public void EnsurePinnedBuild_AcceptsNoPinOrThePinnedBuild(string? pin) =>
        CloakBrowserSession.EnsurePinnedBuild(pin, "158.0.8127.36");

    [Fact]
    public void EnsurePinnedBuild_FailsWhenCloakBrowserIgnoredThePin()
    {
        var failure = Assert.Throws<InvalidOperationException>(() => CloakBrowserSession.EnsurePinnedBuild("156.0.8078.47.1", "158.0.8127.36"));

        Assert.Contains("156.0.8078.47.1", failure.Message, StringComparison.Ordinal);
        Assert.Contains("158.0.8127.36", failure.Message, StringComparison.Ordinal);
    }
}
