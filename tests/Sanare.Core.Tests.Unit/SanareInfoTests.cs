namespace Sanare.Core.Tests.Unit;

public class SanareInfoTests
{
    [Fact]
    public void Version_IsNotEmpty() => Assert.False(string.IsNullOrWhiteSpace(SanareInfo.Version));
}
