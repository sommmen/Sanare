using System.ComponentModel;
using System.Diagnostics;

namespace Sanare.Core.Browser;

/// <summary>Runs short scripts on the Python that has the browser tooling (Scrapling, Camoufox) installed.</summary>
public static class PythonRunner
{
    /// <summary>The environment variable naming the Python interpreter; defaults to <c>python</c> (<c>python3</c> off Windows).</summary>
    public const string PythonVariable = "SANARE_PYTHON";

    /// <summary>Gets the Python interpreter scripts run on.</summary>
    public static string Python => Environment.GetEnvironmentVariable(PythonVariable) is { Length: > 0 } custom
        ? custom
        : OperatingSystem.IsWindows() ? "python" : "python3";

    /// <summary>
    /// Runs <paramref name="script"/> and returns its standard output, or <see langword="null"/> when Python is missing,
    /// the script fails, or it runs longer than <paramref name="timeout"/>.
    /// </summary>
    internal static async Task<string?> TryRunAsync(string script, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(Python)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "-c", script },
        };

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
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

                return null;
            }

            var stdout = await output.ConfigureAwait(false);
            await ObserveAsync(error).ConfigureAwait(false);
            return process.ExitCode == 0 ? stdout : null;
        }
        catch (Win32Exception)
        {
            return null;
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

    private static async Task ObserveAsync(params Task[] reads)
    {
        foreach (var read in reads)
        {
            try
            {
                await read.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException)
            {
            }
        }
    }
}
