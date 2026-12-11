using System.Net;
using Sanare.Core.Browser;
using Sanare.Core.Throttling;

namespace Sanare.Core.Tests.Unit.Browser;

[Collection(nameof(BrowserLauncherTests))]
public sealed class LightpandaBrowserSessionTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("sanare-test-lightpanda-session-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void BuildArguments_ServesCdpOnTheLoopbackPortOnly() =>
        Assert.Equal(["serve", "--host", "127.0.0.1", "--port", "9333"], LightpandaBrowserSession.BuildArguments(9333));

    [Fact]
    public void ProcessEnvironment_DisablesTelemetry() =>
        Assert.Equal("true", LightpandaBrowserSession.ProcessEnvironment()["LIGHTPANDA_DISABLE_TELEMETRY"]);

    [Fact]
    public async Task LaunchAsync_RunsTheFakeBinaryWithServeOnAFreePortAndStopsItOnDispose()
    {
        var ct = TestContext.Current.CancellationToken;
        var port = DevTools.FreeLoopbackPort();
        var argumentsFile = Path.Combine(_directory, "arguments.txt");
        var binary = FakeBinary($"echo %* > \"{argumentsFile}\"\r\nping -n 60 127.0.0.1 > nul", $"echo \"$@\" > '{argumentsFile}'\nexec sleep 60");
        using var server = Serve(port, """{"Browser": "Lightpanda/1.0", "Lightpanda-Version": "1.0.7"}""");
        var limiter = new HostRateLimiter();

        var session = await LightpandaBrowserSession.LaunchAsync(binary, port, limiter, ct);
        try
        {
            Assert.True(session.IsAlive);
            Assert.Same(limiter, session.RateLimiter);
            Assert.Equal(BrowserProtocol.Cdp, session.Protocol);
            Assert.Equal(new Uri($"http://127.0.0.1:{port}"), session.DirectEndpoint);
            Assert.NotEqual(session.DirectEndpoint, session.Endpoint);
            Assert.Equal(session.Endpoint.Port, session.CdpPort);
            Assert.Contains("Lightpanda", await new HttpClient().GetStringAsync(new Uri(session.Endpoint, "json/version"), ct), StringComparison.Ordinal);
            Assert.Equal(BrowserBackend.Lightpanda, BrowserLauncher.BackendOf(session));
            Assert.Contains($"serve --host 127.0.0.1 --port {port}", await ReadWrittenAsync(argumentsFile, ct), StringComparison.Ordinal);

            await session.DisposeAsync();
            Assert.False(session.IsAlive);
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => new HttpClient().GetStringAsync(new Uri(session.Endpoint, "json/version"), ct));
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    [Fact]
    public async Task LaunchAsync_IgnoresAnAnswerFromAnotherBrowserOnTheSamePort()
    {
        var port = DevTools.FreeLoopbackPort();
        var binary = FakeBinary("ping -n 60 127.0.0.1 > nul", "exec sleep 60");
        using var server = Serve(port, """{"Browser": "Chrome/150.0"}""");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LightpandaBrowserSession.LaunchAsync(binary, port, new HostRateLimiter(), timeout.Token));
    }

    [Fact]
    public async Task LaunchAsync_ReportsABinaryThatExitsBeforeItsEndpointAnswers()
    {
        var binary = FakeBinary("exit /b 3", "exit 3");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LightpandaBrowserSession.LaunchAsync(binary, DevTools.FreeLoopbackPort(), new HostRateLimiter(), TestContext.Current.CancellationToken));

        Assert.Contains("exited with code 3", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FindExecutable_PrefersTheConfiguredPathAndRejectsAMissingFile()
    {
        var binary = FakeBinary("exit /b 0", "exit 0");
        var previous = Environment.GetEnvironmentVariable(LightpandaBrowserSession.ExecutablePathVariable);
        try
        {
            Environment.SetEnvironmentVariable(LightpandaBrowserSession.ExecutablePathVariable, binary);
            Assert.Equal(binary, await LightpandaBrowserSession.FindExecutableAsync(TestContext.Current.CancellationToken));

            Environment.SetEnvironmentVariable(LightpandaBrowserSession.ExecutablePathVariable, binary + ".missing");
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => LightpandaBrowserSession.FindExecutableAsync(TestContext.Current.CancellationToken));
            Assert.Contains(LightpandaBrowserSession.ExecutablePathVariable, failure.Message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(LightpandaBrowserSession.ExecutablePathVariable, previous);
        }
    }

    // The fake endpoint answers before the script has necessarily written the file, so wait for its content.
    private static async Task<string> ReadWrittenAsync(string path, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            try
            {
                var text = await File.ReadAllTextAsync(path, ct);
                if (text.Length > 0 || DateTime.UtcNow >= deadline)
                {
                    return text;
                }
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or IOException)
            {
                if (DateTime.UtcNow >= deadline)
                {
                    throw;
                }
            }

            await Task.Delay(25, ct);
        }
    }

    // A script stands in for the binary: Lightpanda is a native executable that is never downloaded in tests.
    private string FakeBinary(string windowsScript, string unixScript)
    {
        var path = Path.Combine(_directory, OperatingSystem.IsWindows() ? "lightpanda.cmd" : "lightpanda");
        File.WriteAllText(path, OperatingSystem.IsWindows() ? $"@echo off\r\n{windowsScript}\r\n" : $"#!/bin/sh\n{unixScript}\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    private static HttpListener Serve(int port, string versionJson)
    {
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                try
                {
                    var context = await listener.GetContextAsync();
                    var body = System.Text.Encoding.UTF8.GetBytes(versionJson);
                    await context.Response.OutputStream.WriteAsync(body);
                    context.Response.Close();
                }
                catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }
            }
        });
        return listener;
    }
}
