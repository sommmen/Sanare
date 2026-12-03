namespace Sanare.Core.Browser;

/// <summary>Decides whether Chromium has to run without its sandbox because the sandbox cannot work on this machine.</summary>
internal static class ChromiumSandbox
{
    /// <summary>The environment variable forcing the decision: <c>1</c>/<c>true</c> disables the sandbox, <c>0</c>/<c>false</c> keeps it.</summary>
    public const string NoSandboxVariable = "SANARE_BROWSER_NO_SANDBOX";

    // Each sysctl, with the value that means unprivileged user namespaces (which Chromium's sandbox needs) are unavailable.
    private static readonly (string Path, string Blocking)[] BlockingSettings =
    [
        ("/proc/sys/kernel/apparmor_restrict_unprivileged_userns", "1"),
        ("/proc/sys/kernel/unprivileged_userns_clone", "0"),
        ("/proc/sys/user/max_user_namespaces", "0"),
    ];

    public static bool ShouldDisable() => ShouldDisable(
        Environment.GetEnvironmentVariable(NoSandboxVariable),
        OperatingSystem.IsLinux(),
        Environment.IsPrivilegedProcess,
        InContainer(),
        ReadSetting);

    internal static bool ShouldDisable(string? setting, bool linux, bool privileged, bool container, Func<string, string?> readSetting)
    {
        switch (setting?.Trim().ToLowerInvariant())
        {
            case "1" or "true":
                return true;
            case "0" or "false":
                return false;
        }

        return linux
            && (privileged
                || container
                || BlockingSettings.Any(blocking => readSetting(blocking.Path)?.Trim() == blocking.Blocking));
    }

    private static bool InContainer() =>
        OperatingSystem.IsLinux()
        && (File.Exists("/.dockerenv")
            || File.Exists("/run/.containerenv")
            || string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase));

    private static string? ReadSetting(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
