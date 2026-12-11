using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Unit.Browser;

public class PythonResolverTests
{
    private static Func<string, CancellationToken, Task<Version?>> Probe(params (string Command, string? Version)[] installed) =>
        (command, _) => Task.FromResult(installed.FirstOrDefault(entry => entry.Command == command).Version is { } version ? Version.Parse(version) : null);

    [Fact]
    public async Task Resolve_UsesTheConfiguredPythonWithoutProbing()
    {
        var probed = false;

        var choice = await PythonResolver.ResolveAsync("/opt/python/bin/python", ["python"], (_, _) => { probed = true; return Task.FromResult<Version?>(null); }, TestContext.Current.CancellationToken);

        Assert.Equal(new PythonChoice(PythonKind.Configured, "/opt/python/bin/python"), choice);
        Assert.False(probed);
    }

    [Fact]
    public async Task Resolve_UsesTheFirstPythonOnPathThatIsRecentEnough()
    {
        var choice = await PythonResolver.ResolveAsync(null, ["python", "python3"], Probe(("python", "3.9"), ("python3", "3.12")), TestContext.Current.CancellationToken);

        Assert.Equal(new PythonChoice(PythonKind.System, "python3"), choice);
    }

    [Theory]
    [InlineData("3.10", true)]
    [InlineData("3.9", false)]
    [InlineData("2.7", false)]
    public async Task Resolve_AcceptsPython310AndNewerOnly(string version, bool accepted)
    {
        var choice = await PythonResolver.ResolveAsync(null, ["python"], Probe(("python", version)), TestContext.Current.CancellationToken);

        Assert.Equal(accepted ? PythonKind.System : PythonKind.Uv, choice.Kind);
    }

    [Fact]
    public async Task Resolve_BootstrapsUvWhenNoPythonIsFound()
    {
        var choice = await PythonResolver.ResolveAsync(null, ["python", "python3"], Probe(), TestContext.Current.CancellationToken);

        Assert.Equal(new PythonChoice(PythonKind.Uv, null), choice);
    }

    [Theory]
    [InlineData("Python 3.12.4", 3, 12)]
    [InlineData("Python 3.10.0\r\n", 3, 10)]
    [InlineData("Python 3.13.0rc1", 3, 13)]
    public void ParseVersion_ReadsMajorAndMinor(string output, int major, int minor) =>
        Assert.Equal(new Version(major, minor), PythonResolver.ParseVersion(output));

    [Theory]
    [InlineData("")]
    [InlineData("Python was not found; run without arguments to install from the Microsoft Store")]
    public void ParseVersion_ReturnsNullWhenNoVersionIsReported(string output) =>
        Assert.Null(PythonResolver.ParseVersion(output));
}
