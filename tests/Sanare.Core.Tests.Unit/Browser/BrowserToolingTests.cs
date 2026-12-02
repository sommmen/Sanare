using System.Text.Json;
using System.Text.RegularExpressions;
using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Unit.Browser;

public partial class BrowserToolingTests
{
    [Theory]
    [InlineData("scrapling", "scrapling[fetchers]")]
    [InlineData("camoufox", "camoufox[geoip]")]
    public void PythonManifests_PinEveryPackageToAnExactVersion(string tool, string package)
    {
        var lines = BrowserTooling.ReadManifest(tool, "requirements.txt")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !line.StartsWith('#'))
            .ToList();

        Assert.Contains(lines, line => line.StartsWith(package + "==", StringComparison.Ordinal));
        Assert.All(lines, line => Assert.Matches(ExactPin(), line));
    }

    [Fact]
    public void AgentBrowserManifest_PinsAnExactVersion()
    {
        using var manifest = JsonDocument.Parse(BrowserTooling.ReadManifest("agent-browser", "package.json"));

        var version = manifest.RootElement.GetProperty("dependencies").GetProperty("agent-browser").GetString();

        Assert.Matches(@"^\d+\.\d+\.\d+$", version);
    }

    [Fact]
    public void Stamp_ChangesWhenThePinChangesButNotWithLineEndings()
    {
        var current = BrowserTooling.Stamp("camoufox[geoip]==0.5.9\n");

        Assert.Equal(current, BrowserTooling.Stamp("camoufox[geoip]==0.5.9\r\n"));
        Assert.NotEqual(current, BrowserTooling.Stamp("camoufox[geoip]==0.5.10\n"));
    }

    [Fact]
    public void FindAgentBrowserExecutable_FindsTheNativeBinaryNpmInstalledForThisPlatform()
    {
        var toolDir = Directory.CreateTempSubdirectory("sanare-test-tool-").FullName;
        try
        {
            Assert.Null(BrowserTooling.FindAgentBrowserExecutable(toolDir));

            var bin = Path.Combine(toolDir, "node_modules", "@agent-browser", "cli-test", "bin");
            Directory.CreateDirectory(bin);
            var executable = Path.Combine(bin, OperatingSystem.IsWindows() ? "agent-browser.exe" : "agent-browser");
            File.WriteAllText(executable, string.Empty);

            Assert.Equal(executable, BrowserTooling.FindAgentBrowserExecutable(toolDir));
        }
        finally
        {
            Directory.Delete(toolDir, recursive: true);
        }
    }

    [Fact]
    public void ToolsDirectory_HonoursTheOverride()
    {
        var previous = Environment.GetEnvironmentVariable(BrowserTooling.ToolsDirectoryVariable);
        Environment.SetEnvironmentVariable(BrowserTooling.ToolsDirectoryVariable, "/opt/sanare-tools");
        try
        {
            Assert.Equal("/opt/sanare-tools", BrowserTooling.ToolsDirectory);
        }
        finally
        {
            Environment.SetEnvironmentVariable(BrowserTooling.ToolsDirectoryVariable, previous);
        }
    }

    [GeneratedRegex(@"^[a-z0-9_.-]+(\[[a-z0-9_,-]+\])?==\d+(\.\d+)*$")]
    private static partial Regex ExactPin();
}
