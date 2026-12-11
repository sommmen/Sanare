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

    /// <summary>
    /// The environment variable holding a GitHub token for <c>camoufox fetch</c>, which lists GitHub releases and is rate limited
    /// without one. Only that step receives it, as <c>GITHUB_TOKEN</c>; every other install command runs without it.
    /// </summary>
    public const string GitHubTokenVariable = "SANARE_GITHUB_TOKEN";

    /// <summary>The environment variable naming the Python interpreter used to create the managed environments.</summary>
    public const string PythonVariable = "SANARE_PYTHON";

    /// <summary>
    /// The environment variable naming an existing <c>uv</c> executable. It is used to create the managed environments when no
    /// suitable Python is found, so Sanare downloads no uv of its own.
    /// </summary>
    public const string UvVariable = "SANARE_UV";

    /// <summary>
    /// The environment variable replacing the base URL the pinned uv release is downloaded from (default:
    /// <c>https://github.com/astral-sh/uv/releases/download</c>); the archive is fetched from <c>&lt;base&gt;/&lt;version&gt;/uv-&lt;target&gt;.&lt;zip|tar.gz&gt;</c>
    /// and still checked against the pinned SHA-256.
    /// </summary>
    public const string UvMirrorVariable = "SANARE_UV_MIRROR";

    /// <summary>
    /// The environment variable replacing the base URL the pinned Lightpanda release is downloaded from (default:
    /// <c>https://github.com/lightpanda-io/browser/releases/download</c>); the binary is fetched from
    /// <c>&lt;base&gt;/&lt;version&gt;/lightpanda-&lt;arch&gt;-&lt;os&gt;</c> and still checked against the pinned SHA-256.
    /// </summary>
    public const string LightpandaMirrorVariable = "SANARE_LIGHTPANDA_MIRROR";

    /// <summary>
    /// Camoufox's own environment variable naming a browser executable to launch. When it names an existing file, Sanare
    /// skips <c>camoufox fetch</c> and Camoufox launches that pre-seeded build, so no browser is downloaded.
    /// </summary>
    public const string CamoufoxExecutableVariable = "CAMOUFOX_EXECUTABLE_PATH";

    private static readonly TimeSpan StepTimeout = TimeSpan.FromMinutes(20);

    private const string ManagedPythonVersion = "3.12";

    // Covers every step of one install (venv, pip, browser download), each of which may take up to StepTimeout.
    private static readonly TimeSpan InstallBudget = TimeSpan.FromMinutes(45);
    private static readonly TimeSpan FailureCooldown = TimeSpan.FromMinutes(10);
    private static readonly ConcurrentDictionary<string, Lazy<Task<EnsureResult>>> Installs = new();
    private static readonly ConcurrentDictionary<string, (DateTimeOffset At, Exception Error)> Failures = new();

    /// <summary>Gets the directory managed tools are installed under.</summary>
    public static string ToolsDirectory => ResolveToolsDirectory(Environment.GetEnvironmentVariable(ToolsDirectoryVariable));

    internal static string ResolveToolsDirectory(string? custom) => custom is { Length: > 0 }
        ? custom
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "Sanare", "tools");

    /// <summary>Gets the Python interpreter <c>SANARE_PYTHON</c> names, else the platform default; the installs fall back to uv when neither is a Python 3.10+.</summary>
    public static string Python => Environment.GetEnvironmentVariable(PythonVariable) is { Length: > 0 } custom
        ? custom
        : OperatingSystem.IsWindows() ? "python" : "python3";

    /// <summary>Installs or updates Scrapling and its Chromium, returning the Python of its environment.</summary>
    /// <exception cref="InvalidOperationException">The installation failed; the message carries the failing step's output.</exception>
    public static Task<string> EnsureScraplingAsync(CancellationToken cancellationToken = default) =>
        EnsureAsync(
            "scrapling",
            "requirements.txt",
            async (manifest, ct) => PythonManifest(manifest, (await PythonResolver.CurrentAsync(ct).ConfigureAwait(false)).Kind),
            InstallScraplingAsync,
            cancellationToken);

    /// <summary>Installs or updates Camoufox and its browser, returning the Python of its environment.</summary>
    /// <exception cref="InvalidOperationException">The installation failed; the message carries the failing step's output.</exception>
    public static Task<string> EnsureCamoufoxAsync(CancellationToken cancellationToken = default) =>
        EnsureAsync(
            "camoufox",
            "requirements.txt",
            async (manifest, ct) => PythonManifest(
                CamoufoxManifest(manifest, PreseededCamoufox(Environment.GetEnvironmentVariable(CamoufoxExecutableVariable))),
                (await PythonResolver.CurrentAsync(ct).ConfigureAwait(false)).Kind),
            InstallCamoufoxAsync,
            cancellationToken);

    /// <summary>Installs or updates the agent-browser CLI, returning its native executable.</summary>
    /// <exception cref="InvalidOperationException">The installation failed; the message carries the failing step's output.</exception>
    public static Task<string> EnsureAgentBrowserAsync(CancellationToken cancellationToken = default) =>
        EnsureAsync("agent-browser", "package.json", InstallAgentBrowserAsync, cancellationToken);

    /// <summary>
    /// Downloads the pinned Lightpanda release for this platform, checks its SHA-256 and returns the executable. Not part of
    /// <see cref="EnsureAllAsync(CancellationToken)"/>: the backend is opt-in and has no build for Windows.
    /// </summary>
    /// <exception cref="InvalidOperationException">Lightpanda has no build for this platform, or the download failed or did not match its pinned checksum.</exception>
    public static Task<string> EnsureLightpandaAsync(CancellationToken cancellationToken = default) =>
        LightpandaBootstrap.UnsupportedReason(LightpandaBootstrap.CurrentTarget()) is { } unsupported
            ? Task.FromException<string>(new InvalidOperationException(unsupported + "."))
            : EnsureAsync(
                "lightpanda",
                "lightpanda.json",
                (directory, manifestFile, ct) => InstallLightpandaAsync(directory, manifestFile, ct),
                cancellationToken);

    /// <summary>
    /// Installs or updates every managed tool at once, so the first launch after an update does not block while it installs.
    /// </summary>
    /// <exception cref="AggregateException">One or more installations failed; the others still completed.</exception>
    public static Task EnsureAllAsync(CancellationToken cancellationToken = default) =>
        EnsureAllAsync(
            [
                EnsureScraplingAsync,
                EnsureCamoufoxAsync,
                EnsureAgentBrowserAsync,
            ],
            cancellationToken);

    internal static async Task EnsureAllAsync(IReadOnlyList<Func<CancellationToken, Task<string>>> tools, CancellationToken cancellationToken)
    {
        var installs = tools.Select(tool => tool(cancellationToken)).ToList();
        try
        {
            await Task.WhenAll(installs).ConfigureAwait(false);
        }
        catch
        {
            var failures = installs.Where(install => install.IsFaulted).SelectMany(install => install.Exception!.InnerExceptions).ToList();
            if (failures.Count == 0)
            {
                throw;
            }

            throw new AggregateException("Some browser tools could not be installed.", failures);
        }
    }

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

        startInfo.Environment.Remove(GitHubTokenVariable);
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

    private static Task<string> EnsureAsync(
        string tool,
        string manifestFile,
        Func<string, string, CancellationToken, Task<string>> install,
        CancellationToken cancellationToken) =>
        EnsureAsync(tool, manifestFile, (manifest, _) => Task.FromResult(manifest), install, cancellationToken);

    private static async Task<string> EnsureAsync(
        string tool,
        string manifestFile,
        Func<string, CancellationToken, Task<string>> effectiveManifest,
        Func<string, string, CancellationToken, Task<string>> install,
        CancellationToken cancellationToken)
    {
        if (Failures.TryGetValue(tool, out var failure) && DateTimeOffset.UtcNow - failure.At < FailureCooldown)
        {
            throw new InvalidOperationException(failure.Error.Message, failure.Error);
        }

        var manifest = await effectiveManifest(ReadManifest(tool, manifestFile), cancellationToken).ConfigureAwait(false);

        // A cached path is dropped when its files are gone (another process updated the tool), when the effective
        // manifest changed, or when it is a fallback to an old version, so the update is retried once the cooldown has passed.
        if (Installs.TryGetValue(tool, out var cached)
            && cached.IsValueCreated
            && cached.Value.IsCompletedSuccessfully
            && cached.Value.Result is var result
            && (!File.Exists(result.Executable)
                || result.Manifest != manifest
                || (result.FellBack && DateTimeOffset.UtcNow - result.At >= FailureCooldown)))
        {
            Installs.TryRemove(new(tool, cached));
        }

        var lazy = Installs.GetOrAdd(tool, _ => new Lazy<Task<EnsureResult>>(() => EnsureCoreAsync(tool, manifestFile, manifest, install)));
        try
        {
            return (await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false)).Executable;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Installs.TryRemove(new(tool, lazy));
            Failures[tool] = (DateTimeOffset.UtcNow, exception);
            throw;
        }
    }

    internal static async Task<string> EnsureUnderLockAsync(
        string tool,
        string manifestFile,
        string manifest,
        Func<string, string, CancellationToken, Task<string>> install) =>
        (await EnsureCoreAsync(tool, manifestFile, manifest, install).ConfigureAwait(false)).Executable;

    private static async Task<EnsureResult> EnsureCoreAsync(
        string tool,
        string manifestFile,
        string manifest,
        Func<string, string, CancellationToken, Task<string>> install)
    {
        var stamp = Stamp(manifest);
        var toolRoot = Path.Combine(ToolsDirectory, tool);
        Directory.CreateDirectory(toolRoot);
        var currentFile = Path.Combine(toolRoot, "current");

        // Another process may be mid-install, so the wait for it gets its own budget on top of this install's.
        using (var lockWait = new CancellationTokenSource(InstallBudget + TimeSpan.FromMinutes(5)))
        {
            await using var gate = await AcquireLockAsync(Path.Combine(toolRoot, ".lock"), lockWait.Token).ConfigureAwait(false);
            using var budget = new CancellationTokenSource(InstallBudget);
            var current = await ReadCurrentAsync(currentFile, budget.Token).ConfigureAwait(false);
            if (current is { InstalledStamp: var installed, Executable: var executable } && installed == stamp && File.Exists(executable))
            {
                // A running browser may have kept an old version's folder alive past the update that replaced it.
                RemoveOtherVersions(toolRoot, Path.Combine(toolRoot, stamp[..16]));
                return new EnsureResult(executable, manifest, false, DateTimeOffset.UtcNow);
            }

            // Each pin installs into its own folder and only replaces the current one once it fully works, so a failed
            // update (offline, registry error, timeout) leaves the previous version in use.
            var versionDir = Path.Combine(toolRoot, stamp[..16]);
            TryDeleteDirectory(versionDir);
            Directory.CreateDirectory(versionDir);
            try
            {
                await File.WriteAllTextAsync(Path.Combine(versionDir, manifestFile), manifest, budget.Token).ConfigureAwait(false);
                var installedExecutable = await install(versionDir, manifestFile, budget.Token).ConfigureAwait(false);
                await File.WriteAllTextAsync(currentFile, $"{stamp}\n{installedExecutable}\n", CancellationToken.None).ConfigureAwait(false);
                RemoveOtherVersions(toolRoot, versionDir);
                return new EnsureResult(installedExecutable, manifest, false, DateTimeOffset.UtcNow);
            }
            catch (Exception exception) when (current is { Executable: var previous } && File.Exists(previous)
                && exception is InvalidOperationException or IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                TryDeleteDirectory(versionDir);
                Trace.TraceWarning($"Sanare could not update {tool}, so it keeps using the installed version: {exception.Message}");
                return new EnsureResult(previous, manifest, true, DateTimeOffset.UtcNow);
            }
            catch
            {
                TryDeleteDirectory(versionDir);
                throw;
            }
        }
    }

    /// <summary>
    /// Gets the environment Scrapling's Python at <paramref name="python"/> runs with: Patchright keeps its Chromium inside
    /// that environment, so removing an outdated install also removes its browser build.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> ScraplingEnvironment(string python) => new Dictionary<string, string>
    {
        ["PLAYWRIGHT_BROWSERS_PATH"] = Path.Combine(VenvOf(python), "browsers"),
    };

    internal static string VenvOf(string python) =>
        Path.GetDirectoryName(Path.GetDirectoryName(python))
            ?? throw new ArgumentException($"{python} is not inside a virtual environment.", nameof(python));

    private static async Task<Installed?> ReadCurrentAsync(string currentFile, CancellationToken cancellationToken)
    {
        if (!File.Exists(currentFile))
        {
            return null;
        }

        return (await File.ReadAllTextAsync(currentFile, cancellationToken).ConfigureAwait(false)).Split('\n') is [var stamp, var executable, ..]
            ? new Installed(stamp, executable)
            : null;
    }

    private static void RemoveOtherVersions(string toolRoot, string keep)
    {
        foreach (var directory in Directory.EnumerateDirectories(toolRoot))
        {
            if (!string.Equals(directory, keep, StringComparison.OrdinalIgnoreCase))
            {
                // A running browser can still hold files of the old version; it is removed on a later update instead.
                TryDeleteDirectory(directory);
            }
        }

        foreach (var file in Directory.EnumerateFiles(toolRoot))
        {
            if (Path.GetFileName(file) is not ("current" or ".lock"))
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private static void TryDeleteDirectory(string path)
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

    private static async Task<string> InstallLightpandaAsync(string toolDir, string manifestFile, CancellationToken cancellationToken) =>
        await LightpandaBootstrap.InstallAsync(
            toolDir,
            await File.ReadAllTextAsync(Path.Combine(toolDir, manifestFile), cancellationToken).ConfigureAwait(false),
            LightpandaBootstrap.CurrentTarget(),
            Environment.GetEnvironmentVariable(LightpandaMirrorVariable),
            http: null,
            cancellationToken).ConfigureAwait(false);

    private static async Task<string> InstallScraplingAsync(string toolDir, string manifestFile, CancellationToken cancellationToken)
    {
        var python = await CreateVenvAsync(toolDir, manifestFile, cancellationToken).ConfigureAwait(false);
        await StepAsync(
            "install Scrapling's Chromium",
            python,
            ["-m", "patchright", "install", "chromium"],
            cancellationToken,
            ScraplingEnvironment(python)).ConfigureAwait(false);
        return python;
    }

    private static async Task<string> InstallCamoufoxAsync(string toolDir, string manifestFile, CancellationToken cancellationToken)
    {
        var python = await CreateVenvAsync(toolDir, manifestFile, cancellationToken).ConfigureAwait(false);
        var manifest = await File.ReadAllTextAsync(Path.Combine(toolDir, manifestFile), cancellationToken).ConfigureAwait(false);
        if (PreseededInManifest(manifest) is { } preseeded)
        {
            Trace.TraceInformation($"Sanare skips camoufox fetch because {CamoufoxExecutableVariable} names {preseeded}.");
            return python;
        }

        await StepAsync(
            "fetch the Camoufox browser",
            python,
            ["-m", "camoufox", "fetch"],
            cancellationToken,
            CamoufoxFetchEnvironment(Environment.GetEnvironmentVariable(GitHubTokenVariable))).ConfigureAwait(false);
        return python;
    }

    /// <summary>Returns the pre-seeded Camoufox build <paramref name="executable"/> names, or <see langword="null"/> when it names no file.</summary>
    internal static string? PreseededCamoufox(string? executable) =>
        executable?.Trim() is { Length: > 0 } path && File.Exists(path) ? Path.GetFullPath(path) : null;

    // The pre-seeded build is part of what is installed, so switching it on or off reinstalls instead of reusing a venv
    // that lacks the fetched browser. The marker is a pip comment, so the file stays a valid requirements file.
    internal static string CamoufoxManifest(string manifest, string? preseeded) =>
        preseeded is null ? manifest : $"{manifest.TrimEnd()}\n{PreseededMarker}{preseeded}\n";

    private static readonly string PreseededMarker = $"# browser: {CamoufoxExecutableVariable}=";

    private const string UvPythonMarker = "# python: uv";

    // Whether uv or a system Python created the venv is part of what is installed, so switching between them reinstalls.
    // A system Python adds no marker, which keeps the stamp of every install made before uv support.
    internal static string PythonManifest(string manifest, PythonKind kind) =>
        kind == PythonKind.Uv ? $"{manifest.TrimEnd()}\n{UvPythonMarker}\n" : manifest;

    private static bool CreatedWithUv(string manifest) =>
        manifest.Split('\n').Any(line => line.TrimEnd('\r') == UvPythonMarker);

    // The install reads the decision back from the manifest it was stamped with, so it cannot disagree with the stamp.
    private static string? PreseededInManifest(string manifest) =>
        manifest.Split('\n').Select(line => line.TrimEnd('\r')).FirstOrDefault(line => line.StartsWith(PreseededMarker, StringComparison.Ordinal)) is { } marker
            ? marker[PreseededMarker.Length..]
            : null;

    internal static IReadOnlyDictionary<string, string>? CamoufoxFetchEnvironment(string? token) =>
        token is { Length: > 0 } ? new Dictionary<string, string> { ["GITHUB_TOKEN"] = token } : null;

    private static async Task<string> InstallAgentBrowserAsync(string toolDir, string manifestFile, CancellationToken cancellationToken)
    {
        // pnpm is a .cmd shim on Windows, which CreateProcess cannot start without cmd.exe.
        var (command, prefix) = OperatingSystem.IsWindows() ? ("cmd.exe", new[] { "/d", "/c", "pnpm" }) : ("pnpm", Array.Empty<string>());
        var probe = await RunAsync(command, [.. prefix, "--version"], TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
        if (probe is not { ExitCode: 0 })
        {
            throw new InvalidOperationException(
                "Could not install agent-browser: pnpm was not found on PATH. Sanare does not bootstrap pnpm; run `corepack enable pnpm` or install pnpm 12 (the version CI uses) from https://pnpm.io/installation, then retry.");
        }

        await StepAsync(
            "install agent-browser with pnpm",
            command,
            [.. prefix, "install", "--dir", toolDir, "--prod", "--no-lockfile", "--node-linker=hoisted", "--ignore-workspace", "--ignore-scripts"],
            cancellationToken).ConfigureAwait(false);
        var executable = FindAgentBrowserExecutable(toolDir)
            ?? throw new InvalidOperationException($"pnpm installed agent-browser but no native executable for this platform was found under {toolDir}.");
        if (!OperatingSystem.IsWindows())
        {
            // --ignore-scripts skips the postinstall that marks the binary executable; pnpm 12 fails on unapproved build scripts and older pnpm rejects --allow-build for install.
            File.SetUnixFileMode(executable, File.GetUnixFileMode(executable) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        }

        return executable;
    }

    internal static async Task<string> CreateVenvAsync(string toolDir, string manifestFile, CancellationToken cancellationToken)
    {
        var venv = Path.Combine(toolDir, "venv");
        var manifestPath = Path.Combine(toolDir, manifestFile);
        var python = VenvPython(venv);
        if (CreatedWithUv(await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false)))
        {
            var uv = await EnsureUvAsync(cancellationToken).ConfigureAwait(false);
            var uvEnvironment = UvBootstrap.ProcessEnvironment(ToolsDirectory);
            await StepAsync($"create a Python {ManagedPythonVersion} environment with uv", uv, ["venv", "--python", ManagedPythonVersion, venv], cancellationToken, uvEnvironment).ConfigureAwait(false);
            await StepAsync("install the pinned Python packages with uv", uv, ["pip", "install", "--python", python, "-r", manifestPath], cancellationToken, uvEnvironment).ConfigureAwait(false);
            return python;
        }

        var interpreter = (await PythonResolver.CurrentAsync(cancellationToken).ConfigureAwait(false)).Command ?? Python;
        await StepAsync($"create a Python environment with {interpreter}", interpreter, ["-m", "venv", venv], cancellationToken).ConfigureAwait(false);
        await StepAsync(
            "install the pinned Python packages",
            python,
            ["-m", "pip", "install", "--disable-pip-version-check", "--no-input", "-r", manifestPath],
            cancellationToken).ConfigureAwait(false);
        return python;
    }

    private static async Task<string> EnsureUvAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await UvBootstrap.EnsureAsync(
                ToolsDirectory,
                ReadManifest("uv", "uv.json"),
                UvBootstrap.CurrentTarget(),
                Environment.GetEnvironmentVariable(UvVariable),
                Environment.GetEnvironmentVariable(UvMirrorVariable),
                http: null,
                cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidOperationException(
                $"Could not create a Python environment: no Python {PythonResolver.Minimum} or newer was found on PATH and uv is not available ({exception.Message}) "
                + $"Install Python {PythonResolver.Minimum} or newer, set {PythonVariable} to its path, or set {UvVariable} to a uv executable.",
                exception);
        }
    }

    private static async Task StepAsync(
        string description,
        string fileName,
        IEnumerable<string> arguments,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var result = await RunAsync(fileName, arguments, StepTimeout, cancellationToken, environment).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Could not {description}: '{fileName}' was not found.");
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Could not {description} (exit {result.ExitCode}): {Tail(result.Error + result.Output)}");
        }
    }

    internal static async Task<FileStream> AcquireLockAsync(string path, CancellationToken cancellationToken)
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

    // Windows reports a held lock as ERROR_SHARING_VIOLATION (32) or ERROR_LOCK_VIOLATION (33); .NET on Unix reports a held
    // flock as EWOULDBLOCK, which is errno 11 on Linux and 35 on macOS. Anything else (disk full, read-only) fails fast.
    internal static bool IsLockContention(IOException exception) => OperatingSystem.IsWindows()
        ? (exception.HResult & 0xFFFF) is 32 or 33
        : exception.HResult is 11 or 35;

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

    private sealed record EnsureResult(string Executable, string Manifest, bool FellBack, DateTimeOffset At);

    private sealed record Installed(string InstalledStamp, string Executable);
}
