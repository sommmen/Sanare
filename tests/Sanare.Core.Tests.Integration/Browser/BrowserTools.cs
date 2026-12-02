using System.ComponentModel;
using System.Diagnostics;

namespace Sanare.Core.Tests.Integration.Browser;

/// <summary>Runs the browser tooling's command-line programs.</summary>
internal static class BrowserTools
{
    /// <summary>Runs a command to completion, or returns <see langword="null"/> when it cannot be started.</summary>
    public static async Task<(int ExitCode, string Output)?> RunAsync(string command, IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(command)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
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

            return (process.ExitCode, (await output) + (await error));
        }
        catch (Win32Exception)
        {
            return null;
        }
    }
}
