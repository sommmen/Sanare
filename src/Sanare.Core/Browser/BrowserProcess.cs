using System.ComponentModel;
using System.Diagnostics;

namespace Sanare.Core.Browser;

/// <summary>Starts and stops a browser process that owns a throwaway profile directory.</summary>
internal static class BrowserProcess
{
    /// <exception cref="InvalidOperationException">The process could not be started.</exception>
    public static Process Start(
        string executablePath,
        IEnumerable<string> arguments,
        string profileDir,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var startInfo = new ProcessStartInfo(executablePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            startInfo.Environment[name] = value;
        }

        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Could not start {executablePath}.");
        }
        catch (Win32Exception exception)
        {
            TryDeleteDirectory(profileDir);
            throw new InvalidOperationException($"Could not start {executablePath}.", exception);
        }
        catch
        {
            TryDeleteDirectory(profileDir);
            throw;
        }

        // Browsers are chatty on stdout and stderr; drain both pipes so they never block on a full buffer.
        process.OutputDataReceived += static (_, _) => { };
        process.ErrorDataReceived += static (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    /// <summary>Polls <paramref name="probe"/> until it yields a value, the process exits, or the timeout passes.</summary>
    /// <exception cref="InvalidOperationException">The process exited or the probe never yielded a value.</exception>
    public static async Task<T> WaitForAsync<T>(
        Process process,
        Func<CancellationToken, Task<T?>> probe,
        string description,
        TimeSpan timeout,
        CancellationToken cancellationToken)
        where T : struct
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                throw new InvalidOperationException($"The browser exited with code {process.ExitCode} before {description}.");
            }

            try
            {
                if (await probe(cancellationToken).ConfigureAwait(false) is { } value)
                {
                    return value;
                }
            }
            catch (IOException)
            {
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException($"Timed out waiting until {description}.");
    }

    public static bool IsRunning(Process process)
    {
        try
        {
            return !process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Kills the process tree and deletes its profile directory.</summary>
    public static async Task StopAsync(Process process, string profileDir)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or TimeoutException)
        {
        }
        finally
        {
            process.Dispose();
        }

        // Child processes can hold profile files briefly after the browser exits.
        for (var attempt = 0; attempt < 10 && Directory.Exists(profileDir); attempt++)
        {
            if (TryDeleteDirectory(profileDir))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
        }
    }

    private static bool TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
