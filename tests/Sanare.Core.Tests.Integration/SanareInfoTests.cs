namespace Sanare.Core.Tests.Integration;

public class SanareInfoTests
{
    [Fact]
    public void Version_MatchesAssemblyVersion()
    {
        var assemblyVersion = typeof(SanareInfo).Assembly.GetName().Version;

        Assert.NotNull(assemblyVersion);
        Assert.StartsWith($"{assemblyVersion.Major}.{assemblyVersion.Minor}", SanareInfo.Version, StringComparison.Ordinal);
    }
}
