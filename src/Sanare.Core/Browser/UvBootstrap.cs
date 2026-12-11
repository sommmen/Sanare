using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Sanare.Core.Browser;

/// <summary>
/// Provides the pinned <c>uv</c> that creates the managed Python environments on a machine without a suitable Python: the
/// <c>SANARE_UV</c> binary when set, else the release archive pinned in <c>Tooling/uv/uv.json</c>, downloaded once into
/// <c>&lt;SANARE_TOOLS_DIR&gt;/uv/&lt;version&gt;</c>, checked against its SHA-256 and reused afterwards (so a later install works offline).
/// </summary>
internal static class UvBootstrap
{
    internal const string DefaultBaseUrl = "https://github.com/astral-sh/uv/releases/download";

    private static readonly HttpClient SharedClient = new() { Timeout = TimeSpan.FromMinutes(10) };

    internal sealed record Asset(string Version, string Sha256);

    internal static IReadOnlyDictionary<string, Asset> ParseManifest(string json)
    {
        using var document = JsonDocument.Parse(json);
        var assets = new Dictionary<string, Asset>(StringComparer.Ordinal);
        foreach (var entry in document.RootElement.GetProperty("assets").EnumerateObject())
        {
            assets[entry.Name] = new Asset(
                entry.Value.GetProperty("version").GetString() ?? throw new InvalidOperationException($"The uv manifest has no version for {entry.Name}."),
                entry.Value.GetProperty("sha256").GetString() ?? throw new InvalidOperationException($"The uv manifest has no checksum for {entry.Name}."));
        }

        return assets;
    }

    /// <summary>Returns the uv release target of a platform, or <see langword="null"/> when uv publishes none Sanare supports.</summary>
    internal static string? TargetFor(OSPlatform platform, Architecture architecture, bool musl)
    {
        var cpu = architecture switch
        {
            Architecture.X64 => "x86_64",
            Architecture.Arm64 => "aarch64",
            _ => null,
        };
        if (cpu is null)
        {
            return null;
        }

        if (platform == OSPlatform.Windows)
        {
            return $"{cpu}-pc-windows-msvc";
        }

        if (platform == OSPlatform.OSX)
        {
            return $"{cpu}-apple-darwin";
        }

        return platform == OSPlatform.Linux ? $"{cpu}-unknown-linux-{(musl ? "musl" : "gnu")}" : null;
    }

    internal static string? CurrentTarget() => TargetFor(
        OperatingSystem.IsWindows() ? OSPlatform.Windows : OperatingSystem.IsMacOS() ? OSPlatform.OSX : OperatingSystem.IsLinux() ? OSPlatform.Linux : default,
        RuntimeInformation.OSArchitecture,
        RuntimeInformation.RuntimeIdentifier.Contains("musl", StringComparison.OrdinalIgnoreCase));

    internal static string ArchiveName(string target) => $"uv-{target}.{(target.Contains("windows", StringComparison.Ordinal) ? "zip" : "tar.gz")}";

    internal static string DownloadUrl(string? baseUrl, string version, string target) =>
        $"{(baseUrl is { Length: > 0 } ? baseUrl.TrimEnd('/') : DefaultBaseUrl)}/{version}/{ArchiveName(target)}";

    internal static string ExecutableName(string target) => target.Contains("windows", StringComparison.Ordinal) ? "uv.exe" : "uv";

    internal static string ExtractedDirectory(string toolsDirectory, string version) => Path.Combine(toolsDirectory, "uv", version);

    /// <summary>Returns the settings that keep uv's managed Pythons and cache inside the tools directory.</summary>
    internal static IReadOnlyDictionary<string, string> ProcessEnvironment(string toolsDirectory) => new Dictionary<string, string>
    {
        ["UV_PYTHON_INSTALL_DIR"] = Path.Combine(toolsDirectory, "uv", "python"),
        ["UV_CACHE_DIR"] = Path.Combine(toolsDirectory, "uv", "cache"),
    };

    /// <summary>Returns the path of a usable uv, downloading and extracting the pinned release when none is present yet.</summary>
    /// <exception cref="InvalidOperationException">uv cannot be provided; the message names the URL and checksum involved.</exception>
    internal static async Task<string> EnsureAsync(
        string toolsDirectory,
        string manifestJson,
        string? target,
        string? configuredUv,
        string? baseUrl,
        HttpClient? http,
        CancellationToken cancellationToken)
    {
        if (configuredUv is { Length: > 0 })
        {
            return File.Exists(configuredUv)
                ? Path.GetFullPath(configuredUv)
                : throw new InvalidOperationException($"{BrowserTooling.UvVariable} names '{configuredUv}', which is not an existing file.");
        }

        var assets = ParseManifest(manifestJson);
        if (target is null || !assets.TryGetValue(target, out var asset))
        {
            throw new InvalidOperationException(
                $"Sanare pins no uv release for this platform ({RuntimeInformation.OSDescription}, {RuntimeInformation.OSArchitecture}).");
        }

        var directory = ExtractedDirectory(toolsDirectory, asset.Version);
        var executable = Path.Combine(directory, ExecutableName(target));
        if (File.Exists(executable))
        {
            return executable;
        }

        var uvRoot = Path.Combine(toolsDirectory, "uv");
        Directory.CreateDirectory(uvRoot);
        await using var gate = await BrowserTooling.AcquireLockAsync(Path.Combine(uvRoot, ".lock"), cancellationToken).ConfigureAwait(false);
        if (File.Exists(executable))
        {
            return executable;
        }

        var url = DownloadUrl(baseUrl, asset.Version, target);
        var archive = Path.Combine(uvRoot, $"{ArchiveName(target)}.{Guid.NewGuid():N}.download");
        var staging = Path.Combine(uvRoot, $"{asset.Version}.{Guid.NewGuid():N}.staging");
        try
        {
            await DownloadAsync(http ?? SharedClient, url, archive, cancellationToken).ConfigureAwait(false);
            var actual = await ChecksumAsync(archive, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actual, asset.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Could not install uv: {url} has SHA-256 {actual}, expected {asset.Sha256}.");
            }

            Directory.CreateDirectory(staging);
            await ExtractAsync(archive, staging, target.Contains("windows", StringComparison.Ordinal), cancellationToken).ConfigureAwait(false);
            var extracted = Directory.EnumerateFiles(staging, ExecutableName(target), SearchOption.AllDirectories).FirstOrDefault()
                ?? throw new InvalidOperationException($"Could not install uv: {url} contains no {ExecutableName(target)}.");
            Directory.CreateDirectory(directory);
            File.Move(extracted, executable, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(executable, File.GetUnixFileMode(executable) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidDataException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Could not install uv from {url} (expected SHA-256 {asset.Sha256}): {exception.Message}", exception);
        }
        finally
        {
            DeleteQuietly(archive);
            DeleteDirectoryQuietly(staging);
        }

        RemoveOtherVersions(uvRoot, asset.Version);
        return executable;
    }

    private static async Task DownloadAsync(HttpClient http, string url, string path, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> ChecksumAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
    }

    private static async Task ExtractAsync(string archive, string destination, bool zip, CancellationToken cancellationToken)
    {
        if (zip)
        {
            await ZipFile.ExtractToDirectoryAsync(archive, destination, overwriteFiles: true, cancellationToken).ConfigureAwait(false);
            return;
        }

        await using var file = File.OpenRead(archive);
        await using var gzip = new GZipStream(file, CompressionMode.Decompress);
        await TarFile.ExtractToDirectoryAsync(gzip, destination, overwriteFiles: true, cancellationToken).ConfigureAwait(false);
    }

    // Only folders named like a version are touched; uv's Python installs and cache live beside them and stay.
    private static void RemoveOtherVersions(string uvRoot, string keep)
    {
        foreach (var directory in Directory.EnumerateDirectories(uvRoot))
        {
            var name = Path.GetFileName(directory);
            if (name != keep && Version.TryParse(name, out _))
            {
                DeleteDirectoryQuietly(directory);
            }
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void DeleteDirectoryQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
