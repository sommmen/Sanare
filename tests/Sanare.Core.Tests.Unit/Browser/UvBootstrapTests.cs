using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Unit.Browser;

public class UvBootstrapTests
{
    private const string Windows = "x86_64-pc-windows-msvc";
    private const string Linux = "x86_64-unknown-linux-gnu";

    [Fact]
    public void Manifest_PinsOneVersionWithASha256ForEverySupportedPlatform()
    {
        var assets = UvBootstrap.ParseManifest(BrowserTooling.ReadManifest("uv", "uv.json"));

        var expected = new[] { "x86_64-pc-windows-msvc", "aarch64-pc-windows-msvc", "x86_64-unknown-linux-gnu", "aarch64-unknown-linux-gnu", "x86_64-unknown-linux-musl", "aarch64-unknown-linux-musl", "x86_64-apple-darwin", "aarch64-apple-darwin" };
        Assert.Equal(expected.Order(), assets.Keys.Order());
        Assert.Single(assets.Values.Select(asset => asset.Version).Distinct());
        Assert.All(assets.Values, asset => Assert.Matches("^[0-9a-f]{64}$", asset.Sha256));
        Assert.Matches(@"^\d+\.\d+\.\d+$", assets.Values.First().Version);
    }

    [Theory]
    [InlineData("Windows", Architecture.X64, false, "x86_64-pc-windows-msvc")]
    [InlineData("Windows", Architecture.Arm64, false, "aarch64-pc-windows-msvc")]
    [InlineData("Linux", Architecture.X64, false, "x86_64-unknown-linux-gnu")]
    [InlineData("Linux", Architecture.Arm64, false, "aarch64-unknown-linux-gnu")]
    [InlineData("Linux", Architecture.X64, true, "x86_64-unknown-linux-musl")]
    [InlineData("OSX", Architecture.X64, false, "x86_64-apple-darwin")]
    [InlineData("OSX", Architecture.Arm64, false, "aarch64-apple-darwin")]
    [InlineData("Linux", Architecture.X86, false, null)]
    [InlineData("FreeBSD", Architecture.X64, false, null)]
    public void TargetFor_MapsThePlatformToAUvReleaseAsset(string platform, Architecture architecture, bool musl, string? target) =>
        Assert.Equal(target, UvBootstrap.TargetFor(OSPlatform.Create(platform), architecture, musl));

    [Fact]
    public void DownloadUrl_UsesTheMirrorBaseUrlWhenGiven()
    {
        Assert.Equal("https://github.com/astral-sh/uv/releases/download/0.12.7/uv-x86_64-pc-windows-msvc.zip", UvBootstrap.DownloadUrl(null, "0.12.7", Windows));
        Assert.Equal("https://mirror.example/uv/0.12.7/uv-x86_64-unknown-linux-gnu.tar.gz", UvBootstrap.DownloadUrl("https://mirror.example/uv/", "0.12.7", Linux));
    }

    [Fact]
    public async Task Ensure_DownloadsVerifiesAndExtractsTheZipOnce()
    {
        using var tools = new TempDirectory();
        var archive = Zip("uv-x86_64-pc-windows-msvc/uv.exe", "fake uv");
        var handler = new RecordingHandler(archive);
        using var http = new HttpClient(handler);

        var first = await UvBootstrap.EnsureAsync(tools.Path, Manifest(Windows, archive), Windows, null, "https://mirror.example/uv", http, TestContext.Current.CancellationToken);
        var again = await UvBootstrap.EnsureAsync(tools.Path, Manifest(Windows, archive), Windows, null, "https://mirror.example/uv", http, TestContext.Current.CancellationToken);

        Assert.Equal(first, again);
        Assert.Equal(Path.Combine(tools.Path, "uv", "9.9.9", "uv.exe"), first);
        Assert.Equal("fake uv", await File.ReadAllTextAsync(first, TestContext.Current.CancellationToken));
        Assert.Equal(["https://mirror.example/uv/9.9.9/uv-x86_64-pc-windows-msvc.zip"], handler.Requests);
        Assert.DoesNotContain(Directory.GetFileSystemEntries(Path.Combine(tools.Path, "uv")), entry => entry.EndsWith(".download", StringComparison.Ordinal) || entry.EndsWith(".staging", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Ensure_ExtractsTheTarGzipOfAUnixTarget()
    {
        using var tools = new TempDirectory();
        var archive = TarGz("uv-x86_64-unknown-linux-gnu/uv", "fake uv");
        using var http = new HttpClient(new RecordingHandler(archive));

        var executable = await UvBootstrap.EnsureAsync(tools.Path, Manifest(Linux, archive), Linux, null, null, http, TestContext.Current.CancellationToken);

        Assert.Equal(Path.Combine(tools.Path, "uv", "9.9.9", "uv"), executable);
        Assert.Equal("fake uv", await File.ReadAllTextAsync(executable, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Ensure_RejectsAChecksumMismatchNamingTheUrlAndExpectedChecksum()
    {
        using var tools = new TempDirectory();
        var pinned = Zip("uv.exe", "the pinned build");
        using var http = new HttpClient(new RecordingHandler(Zip("uv.exe", "a tampered build")));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UvBootstrap.EnsureAsync(tools.Path, Manifest(Windows, pinned), Windows, null, null, http, TestContext.Current.CancellationToken));

        Assert.Contains("https://github.com/astral-sh/uv/releases/download/9.9.9/uv-x86_64-pc-windows-msvc.zip", failure.Message);
        Assert.Contains(Sha256(pinned), failure.Message);
        Assert.False(File.Exists(Path.Combine(tools.Path, "uv", "9.9.9", "uv.exe")));
    }

    [Fact]
    public async Task Ensure_ReportsADownloadFailureWithTheUrl()
    {
        using var tools = new TempDirectory();
        var archive = Zip("uv.exe", "x");
        using var http = new HttpClient(new RecordingHandler(archive, HttpStatusCode.NotFound));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UvBootstrap.EnsureAsync(tools.Path, Manifest(Windows, archive), Windows, null, null, http, TestContext.Current.CancellationToken));

        Assert.Contains("uv-x86_64-pc-windows-msvc.zip", failure.Message);
        Assert.Contains(Sha256(archive), failure.Message);
    }

    [Fact]
    public async Task Ensure_ReusesAnExtractedUvWithoutTouchingTheNetwork()
    {
        using var tools = new TempDirectory();
        var archive = Zip("uv.exe", "x");
        var extracted = Path.Combine(tools.Path, "uv", "9.9.9", "uv.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(extracted)!);
        await File.WriteAllTextAsync(extracted, "already here", TestContext.Current.CancellationToken);
        var handler = new RecordingHandler(archive, HttpStatusCode.ServiceUnavailable);
        using var http = new HttpClient(handler);

        var executable = await UvBootstrap.EnsureAsync(tools.Path, Manifest(Windows, archive), Windows, null, null, http, TestContext.Current.CancellationToken);

        Assert.Equal(extracted, executable);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Ensure_UsesTheConfiguredUvWithoutDownloading()
    {
        using var tools = new TempDirectory();
        var configured = Path.Combine(tools.Path, "my-uv");
        await File.WriteAllTextAsync(configured, "uv", TestContext.Current.CancellationToken);
        var handler = new RecordingHandler([]);
        using var http = new HttpClient(handler);

        var executable = await UvBootstrap.EnsureAsync(tools.Path, Manifest(Windows, []), Windows, configured, null, http, TestContext.Current.CancellationToken);

        Assert.Equal(configured, executable);
        Assert.Empty(handler.Requests);
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UvBootstrap.EnsureAsync(tools.Path, Manifest(Windows, []), Windows, configured + ".missing", null, http, TestContext.Current.CancellationToken));
        Assert.Contains(BrowserTooling.UvVariable, missing.Message);
    }

    [Fact]
    public async Task Ensure_FailsForAPlatformWithoutAPinnedRelease()
    {
        using var tools = new TempDirectory();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UvBootstrap.EnsureAsync(tools.Path, Manifest(Windows, []), null, null, null, new HttpClient(new RecordingHandler([])), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Ensure_RemovesAnOlderUvVersionButKeepsUvsPythonInstalls()
    {
        using var tools = new TempDirectory();
        var archive = Zip("uv.exe", "x");
        var older = Path.Combine(tools.Path, "uv", "9.9.8");
        var pythons = Path.Combine(tools.Path, "uv", "python");
        Directory.CreateDirectory(older);
        Directory.CreateDirectory(pythons);
        using var http = new HttpClient(new RecordingHandler(archive));

        await UvBootstrap.EnsureAsync(tools.Path, Manifest(Windows, archive), Windows, null, null, http, TestContext.Current.CancellationToken);

        Assert.False(Directory.Exists(older));
        Assert.True(Directory.Exists(pythons));
    }

    [Fact]
    public void ProcessEnvironment_KeepsUvsPythonsAndCacheUnderTheToolsDirectory()
    {
        var environment = UvBootstrap.ProcessEnvironment("/tools");

        Assert.Equal(Path.Combine("/tools", "uv", "python"), environment["UV_PYTHON_INSTALL_DIR"]);
        Assert.Equal(Path.Combine("/tools", "uv", "cache"), environment["UV_CACHE_DIR"]);
    }

    private static string Manifest(string target, byte[] archive) =>
        $$"""{ "assets": { "{{target}}": { "version": "9.9.9", "sha256": "{{Sha256(archive)}}" } } }""";

    private static string Sha256(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static byte[] Zip(string entryName, string content)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry(entryName).Open(), new UTF8Encoding(false));
            writer.Write(content);
        }

        return stream.ToArray();
    }

    private static byte[] TarGz(string entryName, string content)
    {
        using var stream = new MemoryStream();
        using (var gzip = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, leaveOpen: true))
        {
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, entryName) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) });
        }

        return stream.ToArray();
    }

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
        public string Path { get; } = Directory.CreateTempSubdirectory("sanare-test-uv-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
