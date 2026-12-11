using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Integration.Browser;

/// <summary>
/// Installs a small package into a Python environment created by a uv that Sanare downloads. Opt in with
/// <c>SANARE_TEST_UV=1</c>: it downloads the pinned uv release and a managed CPython, so it needs network access.
/// </summary>
[CollectionDefinition(nameof(UvInstallTests), DisableParallelization = true)]
[Collection(nameof(UvInstallTests))]
public class UvInstallTests
{
    private const string OptInVariable = "SANARE_TEST_UV";

    [Fact]
    public async Task NoPythonOnPath_DownloadsVerifiesAndUsesUvToCreateTheEnvironment()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable(OptInVariable) == "1", $"Set {OptInVariable}=1 to download uv and a managed Python.");
        var cancellationToken = TestContext.Current.CancellationToken;
        var tools = Directory.CreateTempSubdirectory("sanare-test-uv-tools-").FullName;
        var emptyPath = Directory.CreateTempSubdirectory("sanare-test-empty-path-").FullName;
        var saved = new[] { BrowserTooling.ToolsDirectoryVariable, BrowserTooling.PythonVariable, BrowserTooling.UvVariable, BrowserTooling.UvMirrorVariable, "PATH" }
            .ToDictionary(name => name, name => Environment.GetEnvironmentVariable(name));
        try
        {
            Environment.SetEnvironmentVariable(BrowserTooling.ToolsDirectoryVariable, tools);
            Environment.SetEnvironmentVariable(BrowserTooling.PythonVariable, null);
            Environment.SetEnvironmentVariable(BrowserTooling.UvVariable, null);
            Environment.SetEnvironmentVariable(BrowserTooling.UvMirrorVariable, null);
            Environment.SetEnvironmentVariable("PATH", emptyPath);

            var choice = await PythonResolver.CurrentAsync(cancellationToken);
            Assert.Equal(PythonKind.Uv, choice.Kind);

            var toolDir = Path.Combine(tools, "fake");
            Directory.CreateDirectory(toolDir);
            var manifest = BrowserTooling.PythonManifest("idna==3.10\n", choice.Kind);
            await File.WriteAllTextAsync(Path.Combine(toolDir, "requirements.txt"), manifest, cancellationToken);

            var python = await BrowserTooling.CreateVenvAsync(toolDir, "requirements.txt", cancellationToken);

            var uvDirectory = Directory.GetDirectories(Path.Combine(tools, "uv")).Single(directory => Version.TryParse(Path.GetFileName(directory), out _));
            Assert.Single(Directory.GetFiles(uvDirectory, OperatingSystem.IsWindows() ? "uv.exe" : "uv"));
            var run = await BrowserTooling.RunAsync(python, ["-c", "import idna, sys; print(sys.version_info[:2], idna.__version__)"], TimeSpan.FromSeconds(60), cancellationToken);
            Assert.NotNull(run);
            Assert.True(run.ExitCode == 0, run.Error + run.Output);
            Assert.Contains("(3, 12) 3.10", run.Output);
        }
        finally
        {
            foreach (var (name, value) in saved)
            {
                Environment.SetEnvironmentVariable(name, value);
            }

            Directory.Delete(emptyPath, recursive: true);
            TryDelete(tools);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
