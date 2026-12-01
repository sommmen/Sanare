using System.Reflection;

namespace Sanare.Core;

/// <summary>Describes the Sanare library build.</summary>
public static class SanareInfo
{
    /// <summary>Gets the informational version of the Sanare.Core assembly.</summary>
    public static string Version { get; } =
        typeof(SanareInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(SanareInfo).Assembly.GetName().Version?.ToString()
        ?? "unknown";
}
