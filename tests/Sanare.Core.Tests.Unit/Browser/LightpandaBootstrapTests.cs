using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Unit.Browser;

[Collection(nameof(BrowserLauncherTests))]
public class LightpandaBootstrapTests
{
    private const string LinuxX64 = "x86_64-linux";

    [Fact]
    public void Manifest_PinsOneVersionWithASha256ForEveryPlatformLightpandaPublishes()
    {
        var assets = LightpandaBootstrap.ParseManifest(BrowserTooling.ReadManifest("lightpanda", "lightpanda.json"));

        Assert.Equal(["aarch64-linux", "aarch64-macos", "x86_64-linux", "x86_64-macos"], assets.Keys.Order());
        Assert.Single(assets.Values.Select(asset => asset.Version).Distinct());
        Assert.All(assets.Values, asset => Assert.Matches("^[0-9a-f]{64}$", asset.Sha256));
        Assert.Matches(@"^\d+\.\d+\.\d+$", assets.Values.First().Version);
    }

    [Theory]
    [InlineData("Linux", Architecture.X64, "x86_64-linux")]
    [InlineData("Linux", Architecture.Arm64, "aarch64-linux")]
    [InlineData("OSX", Architecture.X64, "x86_64-macos")]
    [InlineData("OSX", Architecture.Arm64, "aarch64-macos")]
    [InlineData("Windows", Architecture.X64, null)]
    [InlineData("Windows", Architecture.Arm64, null)]
    [InlineData("Linux", Architecture.X86, null)]
    [InlineData("FreeBSD", Architecture.X64, null)]
    public void TargetFor_MapsThePlatformToAReleaseAssetAndHasNoneForWindows(string platform, Architecture architecture, string? target) =>
        Assert.Equal(target, LightpandaBootstrap.TargetFor(OSPlatform.Create(platform), architecture));

    [Fact]
    public void UnsupportedReason_NamesWindowsAndWslWhenThereIsNoBuild()
    {
        Assert.Null(LightpandaBootstrap.UnsupportedReason(LinuxX64));
        Assert.Contains("WSL", LightpandaBootstrap.UnsupportedReason(null), StringComparison.Ordinal);
    }

    [Fact]
    public void DownloadUrl_UsesTheMirrorBaseUrlWhenGiven()
    {
        Assert.Equal("https://github.com/lightpanda-io/browser/releases/download/1.0.7/lightpanda-x86_64-linux", LightpandaBootstrap.DownloadUrl(null, "1.0.7", LinuxX64));
        Assert.Equal("https://mirror.example/lp/1.0.7/lightpanda-aarch64-macos", LightpandaBootstrap.DownloadUrl("https://mirror.example/lp/", "1.0.7", "aarch64-macos"));
    }

    [Fact]
    public async Task Install_DownloadsVerifiesAndMarksTheBinaryExecutable()
    {
        using var directory = new TempDirectory();
        var binary = "fake lightpanda"u8.ToArray();
        var handler = new RecordingHandler(binary);
        using var http = new HttpClient(handler);

        var executable = await LightpandaBootstrap.InstallAsync(directory.Path, Manifest(LinuxX64, binary), LinuxX64, "https://mirror.example/lp", http, TestContext.Current.CancellationToken);

        Assert.Equal(Path.Combine(directory.Path, "lightpanda"), executable);
        Assert.Equal(binary, await File.ReadAllBytesAsync(executable, TestContext.Current.CancellationToken));
        Assert.Equal(["https://mirror.example/lp/9.9.9/lightpanda-x86_64-linux"], handler.Requests);
        Assert.Equal([executable], Directory.GetFileSystemEntries(directory.Path));
        if (!OperatingSystem.IsWindows())
        {
            Assert.True(File.GetUnixFileMode(executable).HasFlag(UnixFileMode.UserExecute));
        }
    }

    [Fact]
    public async Task Install_RejectsAChecksumMismatchNamingTheUrlAndExpectedChecksumAndLeavesNothingBehind()
    {
        using var directory = new TempDirectory();
        var pinned = "the pinned build"u8.ToArray();
        using var http = new HttpClient(new RecordingHandler("a tampered build"u8.ToArray()));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LightpandaBootstrap.InstallAsync(directory.Path, Manifest(LinuxX64, pinned), LinuxX64, null, http, TestContext.Current.CancellationToken));

        Assert.Contains("https://github.com/lightpanda-io/browser/releases/download/9.9.9/lightpanda-x86_64-linux", failure.Message);
        Assert.Contains(Sha256(pinned), failure.Message);
        Assert.Empty(Directory.GetFileSystemEntries(directory.Path));
    }

    [Fact]
    public async Task Install_ReportsADownloadFailureWithTheUrlAndExpectedChecksum()
    {
        using var directory = new TempDirectory();
        var binary = "x"u8.ToArray();
        using var http = new HttpClient(new RecordingHandler(binary, HttpStatusCode.NotFound));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LightpandaBootstrap.InstallAsync(directory.Path, Manifest(LinuxX64, binary), LinuxX64, null, http, TestContext.Current.CancellationToken));

        Assert.Contains("lightpanda-x86_64-linux", failure.Message);
        Assert.Contains(Sha256(binary), failure.Message);
    }

    [Fact]
    public async Task Install_FailsWithoutDownloadingOnAPlatformWithoutABuild()
    {
        using var directory = new TempDirectory();
        var handler = new RecordingHandler([]);
        using var http = new HttpClient(handler);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LightpandaBootstrap.InstallAsync(directory.Path, Manifest(LinuxX64, []), null, null, http, TestContext.Current.CancellationToken));

        Assert.Contains("no build", failure.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task EnsureUnderLock_InstallsOnceAndReinstallsOnlyWhenThePinChanges()
    {
        var binary = "fake lightpanda"u8.ToArray();
        var handler = new RecordingHandler(binary);
        using var http = new HttpClient(handler);
        using var tools = new TempDirectory();
        var previous = Environment.GetEnvironmentVariable(BrowserTooling.ToolsDirectoryVariable);
        Environment.SetEnvironmentVariable(BrowserTooling.ToolsDirectoryVariable, tools.Path);
        try
        {
            Task<string> Install(string directory, string manifestFile, CancellationToken ct) =>
                LightpandaBootstrap.InstallAsync(directory, File.ReadAllText(Path.Combine(directory, manifestFile)), LinuxX64, null, http, ct);

            var first = await BrowserTooling.EnsureUnderLockAsync("lightpanda", "lightpanda.json", Manifest(LinuxX64, binary), Install);
            var again = await BrowserTooling.EnsureUnderLockAsync("lightpanda", "lightpanda.json", Manifest(LinuxX64, binary), Install);
            var bumped = await BrowserTooling.EnsureUnderLockAsync("lightpanda", "lightpanda.json", Manifest(LinuxX64, binary).Replace("9.9.9", "9.9.10", StringComparison.Ordinal), Install);

            Assert.Equal(first, again);
            Assert.NotEqual(first, bumped);
            Assert.Equal(
                [
                    "https://github.com/lightpanda-io/browser/releases/download/9.9.9/lightpanda-x86_64-linux",
                    "https://github.com/lightpanda-io/browser/releases/download/9.9.10/lightpanda-x86_64-linux",
                ],
                handler.Requests);
            Assert.False(File.Exists(first));
        }
        finally
        {
            Environment.SetEnvironmentVariable(BrowserTooling.ToolsDirectoryVariable, previous);
        }
    }

    private static string Manifest(string target, byte[] binary) =>
        $$"""{ "assets": { "{{target}}": { "version": "9.9.9", "sha256": "{{Sha256(binary)}}" } } }""";

    private static string Sha256(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private sealed class RecordingHandler(byte[] body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(body) });
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("sanare-test-lightpanda-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
