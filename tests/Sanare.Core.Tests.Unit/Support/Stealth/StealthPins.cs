using System.Text.RegularExpressions;

namespace Sanare.Core.Tests.Stealth;

/// <summary>Reads the browser version pins a stealth run is recorded against out of the committed manifests.</summary>
internal static partial class StealthPins
{
    /// <summary>Returns the version a pip lock file pins <paramref name="package"/> to, or <see langword="null"/>.</summary>
    public static string? FromRequirements(string requirements, string package)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        ArgumentException.ThrowIfNullOrWhiteSpace(package);
        var match = Regex.Match(
            requirements,
            $@"^{Regex.Escape(package)}(\[[^\]]*\])?==(?<version>[^\s;#]+)",
            RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
        return match.Success ? match.Groups["version"].Value : null;
    }

    /// <summary>Returns the version <c>Directory.Packages.props</c> pins the NuGet package <paramref name="id"/> to, or <see langword="null"/>.</summary>
    public static string? FromPackageProps(string props, string id)
    {
        ArgumentNullException.ThrowIfNull(props);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        foreach (Match match in PackageVersion().Matches(props))
        {
            if (string.Equals(match.Groups["id"].Value, id, StringComparison.OrdinalIgnoreCase))
            {
                return match.Groups["version"].Value;
            }
        }

        return null;
    }

    [GeneratedRegex(@"<PackageVersion\s+Include=""(?<id>[^""]+)""\s+Version=""(?<version>[^""]+)""", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PackageVersion();
}
