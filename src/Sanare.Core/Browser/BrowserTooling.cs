using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Sanare.Core.Browser;

/// <summary>
/// Installs and updates the external browser tooling Sanare drives: Scrapling's Chromium, Camoufox and the
/// agent-browser CLI. Each tool is pinned in a manifest under <c>src/Sanare.Core/Browser/Tooling</c> that Renovate
/// keeps current; the first launch after a pin changes reinstalls that tool, so a Renovate bump reaches every machine.
/// </summary>
/// <remarks>
/// Scrapling and Camoufox each get their own Python virtual environment because they require incompatible Playwright
/// versions. Installs live under <c>SANARE_TOOLS_DIR</c> (default: <c>Sanare/tools</c> in the local application data
/// folder) and are serialized across processes with a lock file. CloakBrowser needs none of this: its NuGet package is
/// updated by Renovate and it downloads the latest browser build itself on launch.
/// </remarks>
public static class BrowserTooling
{
    /// <summary>The environment variable overriding where managed tools are installed.</summary>
    public const string ToolsDirectoryVariable = "SANARE_TOOLS_DIR";

    /// <summary>The environment variable naming the Python interpreter used to create the managed environments.</summary>
    public const string PythonVariable = "SANARE_PYTHON";

    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan FailureCooldown = TimeSpan.FromMinutes(10);
    private static readonly ConcurrentDictionary<string, Lazy<Task<string>>> Installs = new();
    private static readonly ConcurrentDictionary<string, (DateTimeOffset At, Exception Error)> Failures = new();

    /// <summary>Gets the directory managed tools are installed under.</summary>
    public static string ToolsDirectory => ResolveToolsDirectory(Environment.GetEnvironmentVariable(ToolsDirectoryVariable));

    internal static string ResolveToolsDirectory(string? custom) => custom is { Length: > 0 }
        ? custom
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "Sanare", "tools");

    /// <summary>Gets the Python interpreter used to create the managed environments.</summary>
    public static string Python => Environment.GetEnvironmentVariable(PythonVariable) is { Length: > 0 } custom
        ? custom
        : OperatingSystem.IsWindows() ? "python" : "python3";

    /// <summary>Installs or updates Scrapling and its Chromium, returning the Python of its environment.</summary>
    /// <exception cref="InvalidOperationException">The installation failed; the message carries the failing step's output.</exception>
    public static Task<string> EnsureScraplingAsync(CancellationToken cancellationToken = default) =>
        EnsureAsync("scrapling", "requirements.txt", InstallScraplingAsync, cancellationToken);

    /// <summary>Installs or updates Camoufox and its browser, returning the Python of its environment.</summary>
    /// <exception cref="InvalidOperationException">The installation failed; the message carries the failing step's output.</exception>
    public static Task<string> EnsureCamoufoxAsync(CancellationToken cancellationToken = default) =>
        EnsureAsync("camoufox", "requirements.txt", InstallCamoufoxAsync, cancellationToken);

    /// <summary>Installs or updates the agent-browser CLI, returning its native executable.</summary>
    /// <exception cref="InvalidOperationException">The installation failed; the message carries the failing step's output.</exception>
    public static Task<string> EnsureAgentBrowserAsync(CancellationToken cancellationToken = default) =>
        EnsureAsync("agent-browser", "package.json", InstallAgentBrowserAsync, cancellationToken);

    /// <summary>Returns the pinned manifest Sanare installs <paramref name="tool"/> from.</summary>
    internal static string ReadManifest(string tool, string file)
    {
        using var stream = typeof(BrowserTooling).Assembly.GetManifestResourceStream($"Sanare.Tooling.{tool}.{file}")
            ?? throw new InvalidOperationException($"The {tool} manifest is not embedded.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    internal static string Stamp(string manifest) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{InstallerVersion}\n{manifest.ReplaceLineEndings("\n")}")));

    internal static string VenvPython(string venv) =>
        OperatingSystem.IsWindows() ? Path.Combine(venv, "Scripts", "python.exe") : Path.Combine(venv, "bin", "python");

    internal static string? FindAgentBrowserExecutable(string toolDir)
    {
        var scope = Path.Combine(toolDir, "node_modules", "@agent-browser");
        if (!Directory.Exists(scope))
        {
            return null;
        }

        var name = OperatingSystem.IsWindows() ? "agent-browser.exe" : "agent-browser";
        return Directory.EnumerateFiles(scope, name, SearchOption.AllDirectories).FirstOrDefault();
    }

    /// <summary>Runs a command to completion; returns <see langword="null"/> when it cannot be started.</summary>
    internal static async Task<CommandResult?> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            startInfo.Environment[name] = value;
        }

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (Win32Exception)
        {
            return null;
        }

        if (process is null)
        {
            return null;
        }

        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                KillQuietly(process);
                await ObserveAsync(output, error).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                return new CommandResult(-1, await TextOf(output).ConfigureAwait(false), $"Timed out after {timeout}.");
            }

            return new CommandResult(process.ExitCode, await TextOf(output).ConfigureAwait(false), await TextOf(error).ConfigureAwait(false));
        }
    }

    // Bump when the install steps change, so existing installs are redone even if no pin moved.
    private const int InstallerVersion = 1;

    private static async Task<string> EnsureAsync(
        string tool,
        string manifestFile,
        Func<string, string, CancellationToken, Task<string>> install,
        CancellationToken cancellationToken)
    {
        if (Failures.TryGetValue(tool, out var failure) && DateTimeOffset.UtcNow - failure.At < FailureCooldown)
        {
            throw new InvalidOperationException(failure.Error.Message, failure.Error);
        }

        var lazy = Installs.GetOrAdd(tool, _ => new Lazy<Task<string>>(() => EnsureUnderLockAsync(tool, manifestFile, install)));
        try
        {
            return await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Installs.TryRemove(new(tool, lazy));
            Failures[tool] = (DateTimeOffset.UtcNow, exception);
            throw;
        }
    }

    private static async Task<string> EnsureUnderLockAsync(
        string tool,
        string manifestFile,
        Func<string, string, CancellationToken, Task<string>> install)
    {
        var manifest = ReadManifest(tool, manifestFile);
        var stamp = Stamp(manifest);
        var root = ToolsDirectory;
        Directory.CreateDirectory(root);
        var toolDir = Path.Combine(root, tool);
        var stampFile = Path.Combine(toolDir, ".sanare-stamp");
        using var timeout = new CancellationTokenSource(InstallTimeout + TimeSpan.FromMinutes(10));

        await using var gate = await AcquireLockAsync(Path.Combine(root, $"{tool}.lock"), timeout.Token).ConfigureAwait(false);
        if (File.Exists(stampFile)
            && (await File.ReadAllTextAsync(stampFile, timeout.Token).ConfigureAwait(false)).Split('\n') is [var installed, var result, ..]
            && installed == stamp
            && File.Exists(result))
        {
            return result;
        }

        if (Directory.Exists(toolDir))
        {
            try
            {
                File.Delete(stampFile);
                Directory.Delete(toolDir, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"Could not replace the outdated {tool} install at {toolDir}; it may be in use. Close anything using it and retry.", exception);
            }
        }

        Directory.CreateDirectory(toolDir);
        await File.WriteAllTextAsync(Path.Combine(toolDir, manifestFile), manifest, timeout.Token).ConfigureAwait(false);
        var executable = await install(toolDir, manifestFile, timeout.Token).ConfigureAwait(false);
        await File.WriteAllTextAsync(stampFile, $"{stamp}\n{executable}\n", timeout.Token).ConfigureAwait(false);
        return executable;
    }

    /// <summary>
    /// Gets the environment Scrapling's Python runs with: Patchright keeps its Chromium inside the managed tool folder, so
    /// replacing the folder on an update also removes the previous browser build.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> ScraplingEnvironment => new Dictionary<string, string>
    {
        ["PLAYWRIGHT_BROWSERS_PATH"] = Path.Combine(ToolsDirectory, "scrapling", "browsers"),
    };

    private static async Task<string> InstallScraplingAsync(string toolDir, string manifestFile, CancellationToken cancellationToken)
    {
        var python = await CreateVenvAsync(toolDir, manifestFile, cancellationToken).ConfigureAwait(false);
        await StepAsync(
            "install Scrapling's Chromium",
            python,
            ["-m", "patchright", "install", "chromium"],
            cancellationToken,
            ScraplingEnvironment).ConfigureAwait(false);
        return python;
    }

    private static async Task<string> InstallCamoufoxAsync(string toolDir, string manifestFile, CancellationToken cancellationToken)
    {
        var python = await CreateVenvAsync(toolDir, manifestFile, cancellationToken).ConfigureAwait(false);
        await StepAsync("fetch the Camoufox browser", python, ["-m", "camoufox", "fetch"], cancellationToken).ConfigureAwait(false);
        return python;
    }

    private static async Task<string> InstallAgentBrowserAsync(string toolDir, string manifestFile, CancellationToken cancellationToken)
    {
        // npm is a .cmd shim on Windows, which CreateProcess cannot start without cmd.exe.
        var (command, prefix) = OperatingSystem.IsWindows() ? ("cmd.exe", new[] { "/d", "/c", "npm" }) : ("npm", Array.Empty<string>());
        await StepAsync(
            "install agent-browser with npm",
            command,
            [.. prefix, "install", "--prefix", toolDir, "--no-audit", "--no-fund", "--omit=dev", "--no-package-lock"],
            cancellationToken).ConfigureAwait(false);
        return FindAgentBrowserExecutable(toolDir)
            ?? throw new InvalidOperationException($"npm installed agent-browser but no native executable for this platform was found under {toolDir}.");
    }

    private static async Task<string> CreateVenvAsync(string toolDir, string manifestFile, CancellationToken cancellationToken)
    {
        var venv = Path.Combine(toolDir, "venv");
        await StepAsync($"create a Python environment with {Python}", Python, ["-m", "venv", venv], cancellationToken).ConfigureAwait(false);
        var python = VenvPython(venv);
        await StepAsync(
            "install the pinned Python packages",
            python,
            ["-m", "pip", "install", "--disable-pip-version-check", "--no-input", "-r", Path.Combine(toolDir, manifestFile)],
            cancellationToken).ConfigureAwait(false);
        return python;
    }

    private static async Task StepAsync(
        string description,
        string fileName,
        IEnumerable<string> arguments,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var result = await RunAsync(fileName, arguments, InstallTimeout, cancellationToken, environment).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Could not {description}: '{fileName}' was not found.");
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Could not {description} (exit {result.ExitCode}): {Tail(result.Error + result.Output)}");
        }
    }

    private static async Task<FileStream> AcquireLockAsync(string path, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            }
            catch (IOException exception) when (IsLockContention(exception))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    // Windows reports a held lock as ERROR_SHARING_VIOLATION (32) or ERROR_LOCK_VIOLATION (33); Unix has no stable code.
    private static bool IsLockContention(IOException exception) =>
        exception is not (FileNotFoundException or DirectoryNotFoundException or PathTooLongException or DriveNotFoundException)
        && (!OperatingSystem.IsWindows() || (exception.HResult & 0xFFFF) is 32 or 33);

    private static string Tail(string text)
    {
        text = text.Trim();
        return text.Length <= 2000 ? text : "..." + text[^2000..];
    }

    private static async Task<string> TextOf(Task<string> read)
    {
        try
        {
            return await read.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException)
        {
            return string.Empty;
        }
    }

    private static async Task ObserveAsync(params Task<string>[] reads)
    {
        foreach (var read in reads)
        {
            await TextOf(read).ConfigureAwait(false);
        }
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
        }
    }

    internal sealed record CommandResult(int ExitCode, string Output, string Error);
}
