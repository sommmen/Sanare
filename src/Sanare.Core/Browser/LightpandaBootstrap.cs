using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Sanare.Core.Browser;

/// <summary>
/// Downloads the pinned Lightpanda release binary for this platform: the asset named in <c>Tooling/lightpanda/lightpanda.json</c>,
/// checked against its SHA-256 before it is made executable. <see cref="BrowserTooling"/> keeps the result under
/// <c>&lt;SANARE_TOOLS_DIR&gt;/lightpanda</c> and reuses it afterwards, so a later launch works offline.
/// </summary>
internal static class LightpandaBootstrap
{
    internal const string DefaultBaseUrl = "https://github.com/lightpanda-io/browser/releases/download";

    private static readonly HttpClient SharedClient = new() { Timeout = TimeSpan.FromMinutes(10) };

    internal sealed record Asset(string Version, string Sha256);

    internal static IReadOnlyDictionary<string, Asset> ParseManifest(string json)
    {
        using var document = JsonDocument.Parse(json);
        var assets = new Dictionary<string, Asset>(StringComparer.Ordinal);
        foreach (var entry in document.RootElement.GetProperty("assets").EnumerateObject())
        {
            assets[entry.Name] = new Asset(
                entry.Value.GetProperty("version").GetString() ?? throw new InvalidOperationException($"The Lightpanda manifest has no version for {entry.Name}."),
                entry.Value.GetProperty("sha256").GetString() ?? throw new InvalidOperationException($"The Lightpanda manifest has no checksum for {entry.Name}."));
        }

        return assets;
    }

    /// <summary>Returns the release asset suffix of a platform, or <see langword="null"/> when Lightpanda publishes no build for it (Windows, 32-bit and other systems).</summary>
    internal static string? TargetFor(OSPlatform platform, Architecture architecture)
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

        if (platform == OSPlatform.Linux)
        {
            return $"{cpu}-linux";
        }

        return platform == OSPlatform.OSX ? $"{cpu}-macos" : null;
    }

    internal static string? CurrentTarget() => TargetFor(
        OperatingSystem.IsMacOS() ? OSPlatform.OSX : OperatingSystem.IsLinux() ? OSPlatform.Linux : default,
        RuntimeInformation.OSArchitecture);

    internal static string AssetName(string target) => $"lightpanda-{target}";

    internal static string DownloadUrl(string? baseUrl, string version, string target) =>
        $"{(baseUrl is { Length: > 0 } ? baseUrl.TrimEnd('/') : DefaultBaseUrl)}/{version}/{AssetName(target)}";

    /// <summary>Returns why Lightpanda cannot run on this machine, or <see langword="null"/> when a build exists for it.</summary>
    internal static string? UnsupportedReason(string? target) => target is null
        ? $"Lightpanda publishes no build for {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture}); it runs on Linux and macOS (x64 and arm64). On Windows run it in WSL and attach with the external backend"
        : null;

    /// <summary>Downloads the pinned binary for <paramref name="target"/> into <paramref name="directory"/> and returns its path.</summary>
    /// <exception cref="InvalidOperationException">No release is pinned for the platform, the download failed or its checksum differs; the message names the URL and the expected checksum.</exception>
    internal static async Task<string> InstallAsync(
        string directory,
        string manifestJson,
        string? target,
        string? baseUrl,
        HttpClient? http,
        CancellationToken cancellationToken)
    {
        if (UnsupportedReason(target) is { } unsupported)
        {
            throw new InvalidOperationException(unsupported + ".");
        }

        var assets = ParseManifest(manifestJson);
        if (!assets.TryGetValue(target!, out var asset))
        {
            throw new InvalidOperationException($"Sanare pins no Lightpanda release for {target}.");
        }

        var url = DownloadUrl(baseUrl, asset.Version, target!);
        var download = Path.Combine(directory, $"{AssetName(target!)}.{Guid.NewGuid():N}.download");
        try
        {
            await DownloadAsync(http ?? SharedClient, url, download, cancellationToken).ConfigureAwait(false);
            var actual = await ChecksumAsync(download, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actual, asset.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Could not install Lightpanda: {url} has SHA-256 {actual}, expected {asset.Sha256}.");
            }

            var executable = Path.Combine(directory, "lightpanda");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(download, File.GetUnixFileMode(download) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }

            File.Move(download, executable, overwrite: true);
            return executable;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Could not install Lightpanda from {url} (expected SHA-256 {asset.Sha256}): {exception.Message}", exception);
        }
        finally
        {
            try
            {
                File.Delete(download);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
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
}
