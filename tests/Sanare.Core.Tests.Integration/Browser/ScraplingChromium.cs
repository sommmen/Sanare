using System.ComponentModel;
using System.Diagnostics;
using Sanare.Core.Browser;

namespace Sanare.Core.Tests.Integration.Browser;

/// <summary>Scrapling's Chromium and the tools around it on this machine.</summary>
internal static class ScraplingChromium
{
    private static readonly Lazy<Task<string?>> Executable = new(() => ScraplingBrowserSession.TryFindChromiumAsync());

    public static string Python => Environment.GetEnvironmentVariable(ScraplingBrowserSession.PythonVariable) is { Length: > 0 } python
        ? python
        : OperatingSystem.IsWindows() ? "python" : "python3";

    /// <summary>Skips the calling test when Scrapling's Chromium is not installed, as in CI.</summary>
    public static async Task SkipUnlessInstalledAsync(CancellationToken cancellationToken)
    {
        var executable = await Executable.Value.WaitAsync(cancellationToken);
        Assert.SkipWhen(executable is null, "Scrapling's Chromium is not installed (pip install \"scrapling[fetchers]\" && scrapling install).");
    }

    /// <summary>Runs a command to completion, or returns <see langword="null"/> when it cannot be started.</summary>
    public static async Task<(int ExitCode, string Output)?> RunAsync(string command, IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        // npm installs CLIs such as agent-browser as .cmd shims on Windows, which CreateProcess cannot start directly.
        var isCmdShim = OperatingSystem.IsWindows() && command == "agent-browser";
        var startInfo = isCmdShim
            ? new ProcessStartInfo("cmd.exe") { ArgumentList = { "/d", "/c", command } }
            : new ProcessStartInfo(command);
        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(startInfo)!;
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw;
            }

            // cmd.exe reports a command it cannot find with exit code 9009.
            if (isCmdShim && process.ExitCode == 9009)
            {
                return null;
            }

            return (process.ExitCode, (await output) + (await error));
        }
        catch (Win32Exception)
        {
            return null;
        }
    }
}
