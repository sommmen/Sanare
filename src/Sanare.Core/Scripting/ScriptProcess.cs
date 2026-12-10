using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Sanare.ScriptHost;

namespace Sanare.Core.Scripting;

/// <summary>Runs one script in a throwaway <c>Sanare.ScriptHost</c> process and kills it when the run ends or runs over.</summary>
internal static class ScriptProcess
{
    private const string HostName = "Sanare.ScriptHost";

    // How long the host gets past the script's own deadline to report a timeout before it is killed.
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);

    // The longest script timeout that, plus the grace, still fits CancellationTokenSource.CancelAfter.
    private static readonly TimeSpan MaxTimeout = TimeSpan.FromMilliseconds(int.MaxValue) - Grace;

    // How long a killed host gets to exit before its working directory is deleted regardless.
    private static readonly TimeSpan KillWait = TimeSpan.FromSeconds(2);

    // Variables the host needs to start .NET and Playwright's driver; everything else, API keys included, is withheld.
    private static readonly string[] InheritedVariables =
    [
        "PATH", "SystemRoot", "windir", "ComSpec", "TEMP", "TMP", "TMPDIR", "HOME", "USERPROFILE", "LOCALAPPDATA", "APPDATA",
        "ProgramFiles", "ProgramFiles(x86)", "ProgramData", "DOTNET_ROOT", "DOTNET_ROOT(x86)", "DOTNET_HOST_PATH", "LANG", "LC_ALL",
    ];

    public static async Task<ScriptResponse> RunAsync(ScriptRequest request, ScriptHttpBroker broker, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var workingDirectory = Path.Combine(Path.GetTempPath(), $"sanare-script-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workingDirectory);
        try
        {
            using var process = Start(workingDirectory);
            return await RunAsync(process, request, broker, timeout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(workingDirectory);
        }
    }

    private static async Task<ScriptResponse> RunAsync(Process process, ScriptRequest request, ScriptHttpBroker broker, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        var errors = new StringBuilder();
        var replies = new SemaphoreSlim(1);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var runToken = deadline.Token;
        process.OutputDataReceived += (_, args) =>
        {
            if (args.Data is { } line && line.StartsWith(ScriptProtocol.HttpMarker, StringComparison.Ordinal))
            {
                _ = AnswerHttpAsync(process, broker, line[ScriptProtocol.HttpMarker.Length..], replies, runToken);
            }
            else
            {
                Append(output, args.Data);
            }
        };
        process.ErrorDataReceived += (_, args) => Append(errors, args.Data);

        deadline.CancelAfter(timeout == Timeout.InfiniteTimeSpan || timeout > MaxTimeout ? Timeout.InfiniteTimeSpan : timeout + Grace);
        try
        {
            try
            {
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                try
                {
                    await WriteLineAsync(process, replies, JsonSerializer.Serialize(request), deadline.Token).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    // The host exited before reading the request; its exit code and error output explain why below.
                }

                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await KillAsync(process).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return new ScriptResponse(null, HostFailure.Timeout, $"The script did not finish within {timeout.TotalSeconds:0} seconds.", null, null);
            }

            var result = Result(output.ToString());
            return result ?? new ScriptResponse(
                null,
                HostFailure.Runtime,
                $"The script host exited with code {process.ExitCode} without a result. {Tail(errors.ToString())}".TrimEnd(),
                null,
                null);
        }
        finally
        {
            if (!HasExited(process))
            {
                await KillAsync(process).ConfigureAwait(false);
            }
        }
    }

    // The host waits for these answers while the script runs, so they are written as they arrive and never after it exits.
    private static async Task AnswerHttpAsync(Process process, ScriptHttpBroker broker, string json, SemaphoreSlim writer, CancellationToken cancellationToken)
    {
        HttpMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<HttpMessage>(json);
        }
        catch (JsonException)
        {
            return;
        }

        if (message is null)
        {
            return;
        }

        string? blocked;
        try
        {
            blocked = await broker.HandleAsync(message, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            blocked = $"The script HTTP call could not be checked: {exception.GetType().Name}: {exception.Message}";
        }

        try
        {
            await WriteLineAsync(process, writer, JsonSerializer.Serialize(new HttpReply(message.Id, blocked)), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The host ended or was killed before it read the answer.
        }
    }

    private static async Task WriteLineAsync(Process process, SemaphoreSlim writer, string line, CancellationToken cancellationToken)
    {
        await writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await process.StandardInput.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            writer.Release();
        }
    }

    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static Process Start(string workingDirectory)
    {
        var directory = AppContext.BaseDirectory;
        var apphost = Path.Combine(directory, OperatingSystem.IsWindows() ? $"{HostName}.exe" : HostName);
        var assembly = Path.Combine(directory, $"{HostName}.dll");

        var startInfo = File.Exists(apphost)
            ? new ProcessStartInfo(apphost)
            : File.Exists(assembly)
                ? new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet") { ArgumentList = { assembly } }
                : throw new FileNotFoundException($"The script host {HostName} was not found next to {typeof(ScriptProcess).Assembly.GetName().Name}.", assembly);
        startInfo.WorkingDirectory = workingDirectory;
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.StandardOutputEncoding = Encoding.UTF8;
        startInfo.StandardErrorEncoding = Encoding.UTF8;

        startInfo.Environment.Clear();
        foreach (var name in InheritedVariables)
        {
            if (Environment.GetEnvironmentVariable(name) is { } value)
            {
                startInfo.Environment[name] = value;
            }
        }

        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";

        return Process.Start(startInfo) ?? throw new InvalidOperationException($"Could not start the script host {startInfo.FileName}.");
    }

    private static void Append(StringBuilder builder, string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (builder)
        {
            builder.AppendLine(line);
        }
    }

    private static ScriptResponse? Result(string output)
    {
        foreach (var line in output.Split('\n').Reverse())
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith(ScriptProtocol.ResultMarker, StringComparison.Ordinal))
            {
                try
                {
                    return JsonSerializer.Deserialize<ScriptResponse>(trimmed[ScriptProtocol.ResultMarker.Length..]);
                }
                catch (JsonException)
                {
                    return null;
                }
            }
        }

        return null;
    }

    private static string Tail(string text)
    {
        text = text.Trim();
        return text.Length <= 500 ? text : text[^500..];
    }

    private static async Task KillAsync(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is AggregateException or NotSupportedException)
        {
            // Some descendants could not be killed; still take down the host itself.
            TryKill(process);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // The host already exited.
        }

        try
        {
            using var wait = new CancellationTokenSource(KillWait);
            await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException)
        {
            // Past the bound the run goes on without waiting any longer.
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill();
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private static void TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A temp folder that cannot be removed right now is not worth failing a run for.
        }
    }
}
