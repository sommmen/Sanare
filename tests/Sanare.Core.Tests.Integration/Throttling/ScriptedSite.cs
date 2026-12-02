using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Sanare.Core.Tests.Integration.Throttling;

/// <summary>
/// A loopback site that answers page requests with scripted statuses and records when each request arrived, so tests
/// can see exactly what a real site would have seen.
/// </summary>
internal sealed class ScriptedSite : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<(int Status, string? RetryAfter)> _script = new();
    private readonly ConcurrentQueue<(string Path, TimeSpan At)> _hits = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Task _loop;

    private ScriptedSite(TcpListener listener)
    {
        _listener = listener;
        Url = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        _loop = AcceptLoopAsync();
    }

    public Uri Url { get; }

    /// <summary>Gets the page requests received so far, in arrival order; favicon requests are left out.</summary>
    public IReadOnlyList<(string Path, TimeSpan At)> Hits => [.. _hits];

    public static ScriptedSite Start()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new ScriptedSite(listener);
    }

    public Uri Page(string name) => new(Url, name);

    /// <summary>Queues the status for the next page request; once the script runs out every request gets 200.</summary>
    public ScriptedSite Then(int status, string? retryAfter = null)
    {
        _script.Enqueue((status, retryAfter));
        return this;
    }

    /// <summary>Returns the time between consecutive page requests.</summary>
    public IReadOnlyList<TimeSpan> Gaps()
    {
        var hits = Hits;
        return [.. hits.Zip(hits.Skip(1), (previous, next) => next.At - previous.At)];
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = RespondAsync(client);
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }
        }
    }

    private async Task RespondAsync(TcpClient client)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                var stream = client.GetStream();
                var buffer = new byte[8192];
                var read = await stream.ReadAsync(buffer, timeout.Token);
                if (read == 0)
                {
                    return;
                }

                var at = _clock.Elapsed;
                var requestLine = Encoding.ASCII.GetString(buffer, 0, read).Split("\r\n")[0].Split(' ');
                var path = requestLine.Length > 1 ? requestLine[1] : "/";
                await stream.WriteAsync(Respond(path, at), timeout.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
            }
        }
    }

    private byte[] Respond(string path, TimeSpan at)
    {
        if (path.StartsWith("/favicon", StringComparison.Ordinal))
        {
            return Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        }

        _hits.Enqueue((path, at));
        var (status, retryAfter) = _script.TryDequeue(out var next) ? next : (200, null);
        var body = $"<!doctype html><html><head><title>{status} {path}</title></head><body>{status}</body></html>";
        var headers = new StringBuilder()
            .Append($"HTTP/1.1 {status} Scripted\r\n")
            .Append("Content-Type: text/html; charset=utf-8\r\n")
            .Append($"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n")
            .Append("Cache-Control: no-store\r\n")
            .Append("Connection: close\r\n");
        if (retryAfter is not null)
        {
            headers.Append($"Retry-After: {retryAfter}\r\n");
        }

        return Encoding.UTF8.GetBytes(headers.Append("\r\n").Append(body).ToString());
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _loop;
        _stop.Dispose();
    }
}
