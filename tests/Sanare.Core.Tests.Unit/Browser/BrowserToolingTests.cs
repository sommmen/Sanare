using System.Text.Json;
using System.Text.RegularExpressions;
using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Unit.Browser;

[Collection(nameof(BrowserLauncherTests))]
public partial class BrowserToolingTests
{
    [Theory]
    [InlineData("scrapling", "scrapling", "patchright")]
    [InlineData("camoufox", "camoufox", "playwright")]
    public void PythonLockFiles_PinEveryPackageIncludingTransitiveOnesToAnExactVersion(string tool, params string[] packages)
    {
        var lines = BrowserTooling.ReadManifest(tool, "requirements.txt")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !line.StartsWith('#'))
            .ToList();

        Assert.All(packages, package => Assert.Contains(lines, line => line.StartsWith(package + "==", StringComparison.Ordinal)));
        Assert.All(lines, line => Assert.Matches(ExactPin(), line));
        Assert.True(lines.Count > packages.Length, "The lock file lists only the top-level packages.");
    }
    [Fact]
    public async Task EnsureAll_StartsEveryToolAndReportsEachFailureAfterTheOthersFinished()
    {
        var started = new List<string>();
        var finished = new TaskCompletionSource();

        var failure = await Assert.ThrowsAsync<AggregateException>(() => BrowserTooling.EnsureAllAsync(
            [
                _ => { started.Add("first"); return Task.FromException<string>(new InvalidOperationException("first failed")); },
                async _ => { started.Add("second"); await finished.Task; return "second"; },
                _ => { started.Add("third"); finished.SetResult(); return Task.FromException<string>(new InvalidOperationException("third failed")); },
            ],
            TestContext.Current.CancellationToken));

        Assert.Equal(["first", "second", "third"], started);
        Assert.Equal(["first failed", "third failed"], failure.InnerExceptions.Select(e => e.Message));
    }

    [Fact]
    public async Task EnsureAll_CompletesWhenEveryToolInstalls() =>
        await BrowserTooling.EnsureAllAsync([_ => Task.FromResult("a"), _ => Task.FromResult("b")], TestContext.Current.CancellationToken);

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
    public void FindAgentBrowserExecutable_FindsTheNativeBinaryPnpmInstalledForThisPlatform()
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
        Assert.Equal("/opt/sanare-tools", BrowserTooling.ResolveToolsDirectory("/opt/sanare-tools"));
        Assert.EndsWith(Path.Combine("Sanare", "tools"), BrowserTooling.ResolveToolsDirectory(null));
    }

    [Fact]
    public async Task EnsureUnderLock_ReinstallsOnAPinChangeAndRemovesTheOldVersion()
    {
        await WithToolsDirectoryAsync(async () =>
        {
            var installs = 0;
            Task<string> Install(string dir, string manifestFile, CancellationToken ct)
            {
                installs++;
                var executable = Path.Combine(dir, "tool.exe");
                File.WriteAllText(executable, string.Empty);
                return Task.FromResult(executable);
            }

            var first = await BrowserTooling.EnsureUnderLockAsync("fake", "pins.txt", "fake==1.0\n", Install);
            var again = await BrowserTooling.EnsureUnderLockAsync("fake", "pins.txt", "fake==1.0\n", Install);
            var bumped = await BrowserTooling.EnsureUnderLockAsync("fake", "pins.txt", "fake==2.0\n", Install);

            Assert.Equal(first, again);
            Assert.Equal(2, installs);
            Assert.NotEqual(first, bumped);
            Assert.True(File.Exists(bumped));
            Assert.False(File.Exists(first));
        });
    }

    [Fact]
    public async Task EnsureUnderLock_SweepsLeftoverVersionFoldersWhenThePinIsAlreadyInstalled()
    {
        await WithToolsDirectoryAsync(async () =>
        {
            Task<string> Install(string dir, string manifestFile, CancellationToken ct)
            {
                var executable = Path.Combine(dir, "tool.exe");
                File.WriteAllText(executable, string.Empty);
                return Task.FromResult(executable);
            }

            var executable = await BrowserTooling.EnsureUnderLockAsync("fake", "pins.txt", "fake==1.0\n", Install);
            var leftover = Path.Combine(BrowserTooling.ToolsDirectory, "fake", "0123456789abcdef");
            Directory.CreateDirectory(leftover);
            File.WriteAllText(Path.Combine(leftover, "old.dll"), string.Empty);

            var again = await BrowserTooling.EnsureUnderLockAsync("fake", "pins.txt", "fake==1.0\n", Install);

            Assert.Equal(executable, again);
            Assert.True(File.Exists(again));
            Assert.False(Directory.Exists(leftover));
        });
    }

    [Fact]
    public async Task EnsureUnderLock_KeepsTheWorkingVersionWhenAnUpdateFails()
    {
        await WithToolsDirectoryAsync(async () =>
        {
            var working = await BrowserTooling.EnsureUnderLockAsync("fake", "pins.txt", "fake==1.0\n", (dir, _, _) =>
            {
                var executable = Path.Combine(dir, "tool.exe");
                File.WriteAllText(executable, string.Empty);
                return Task.FromResult(executable);
            });

            var afterFailure = await BrowserTooling.EnsureUnderLockAsync(
                "fake", "pins.txt", "fake==2.0\n", (_, _, _) => throw new InvalidOperationException("registry unreachable"));

            Assert.Equal(working, afterFailure);
            Assert.True(File.Exists(working));
            Assert.Single(Directory.GetDirectories(Path.Combine(BrowserTooling.ToolsDirectory, "fake")));
        });
    }

    [Fact]
    public async Task EnsureUnderLock_FailsWhenTheFirstInstallFails()
    {
        await WithToolsDirectoryAsync(async () =>
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => BrowserTooling.EnsureUnderLockAsync(
                "fake", "pins.txt", "fake==1.0\n", (_, _, _) => throw new InvalidOperationException("pnpm not found")));

            Assert.Empty(Directory.GetDirectories(Path.Combine(BrowserTooling.ToolsDirectory, "fake")));
        });
    }

    [Fact]
    public void IsLockContention_RetriesOnlyOnAHeldLock()
    {
        var held = OperatingSystem.IsWindows() ? unchecked((int)0x80070020) : 11;
        var diskFull = OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28;

        Assert.True(BrowserTooling.IsLockContention(new IOException("locked", held)));
        Assert.False(BrowserTooling.IsLockContention(new IOException("disk full", diskFull)));
    }

    [Fact]
    public void CamoufoxFetchEnvironment_PassesTheTokenAsGitHubTokenOnlyWhenSet()
    {
        Assert.Null(BrowserTooling.CamoufoxFetchEnvironment(null));
        Assert.Null(BrowserTooling.CamoufoxFetchEnvironment(""));
        Assert.Equal("secret", BrowserTooling.CamoufoxFetchEnvironment("secret")!["GITHUB_TOKEN"]);
    }

    [Fact]
    public void PreseededCamoufox_NamesTheBuildOnlyWhenTheFileExists()
    {
        var executable = Path.GetTempFileName();
        try
        {
            Assert.Null(BrowserTooling.PreseededCamoufox(null));
            Assert.Null(BrowserTooling.PreseededCamoufox(" "));
            Assert.Null(BrowserTooling.PreseededCamoufox(executable + ".missing"));
            Assert.Equal(Path.GetFullPath(executable), BrowserTooling.PreseededCamoufox($" {executable} "));
        }
        finally
        {
            File.Delete(executable);
        }
    }

    [Fact]
    public void CamoufoxManifest_ChangesTheStampWhenAPreseededBuildIsUsed()
    {
        var pins = BrowserTooling.ReadManifest("camoufox", "requirements.txt");

        Assert.Equal(pins, BrowserTooling.CamoufoxManifest(pins, null));
        var preseeded = BrowserTooling.CamoufoxManifest(pins, "/opt/camoufox/camoufox");
        Assert.NotEqual(BrowserTooling.Stamp(pins), BrowserTooling.Stamp(preseeded));
        Assert.NotEqual(BrowserTooling.Stamp(preseeded), BrowserTooling.Stamp(BrowserTooling.CamoufoxManifest(pins, "/opt/other/camoufox")));
        Assert.StartsWith("#", preseeded.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void PythonManifest_ChangesTheStampOnlyWhenUvCreatesTheEnvironment()
    {
        var pins = BrowserTooling.ReadManifest("scrapling", "requirements.txt");

        Assert.Equal(pins, BrowserTooling.PythonManifest(pins, PythonKind.System));
        Assert.Equal(pins, BrowserTooling.PythonManifest(pins, PythonKind.Configured));
        var withUv = BrowserTooling.PythonManifest(pins, PythonKind.Uv);
        Assert.NotEqual(BrowserTooling.Stamp(pins), BrowserTooling.Stamp(withUv));
        Assert.StartsWith("#", withUv.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1], StringComparison.Ordinal);
    }

    private static async Task WithToolsDirectoryAsync(Func<Task> test)
    {
        var previous = Environment.GetEnvironmentVariable(BrowserTooling.ToolsDirectoryVariable);
        var root = Directory.CreateTempSubdirectory("sanare-test-tools-").FullName;
        Environment.SetEnvironmentVariable(BrowserTooling.ToolsDirectoryVariable, root);
        try
        {
            await test();
        }
        finally
        {
            Environment.SetEnvironmentVariable(BrowserTooling.ToolsDirectoryVariable, previous);
            Directory.Delete(root, recursive: true);
        }
    }

    [GeneratedRegex(@"^[a-z0-9_.-]+==\d+(\.\d+)*( ; .+)?$")]
    private static partial Regex ExactPin();
}
