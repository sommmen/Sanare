using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Sanare.Core.Tests.Integration.Scripting;

/// <summary>
/// A loopback site with an HTML page that sets a cookie and a JSON endpoint that echoes the cookie it received, whose
/// answer can be swapped to a status or a challenge body. It records every request with its arrival time.
/// </summary>
internal sealed class JsonApiSite : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<(string Path, TimeSpan At)> _hits = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Task _loop;

    private JsonApiSite(TcpListener listener)
    {
        _listener = listener;
        Url = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        _loop = AcceptLoopAsync();
    }

    public Uri Url { get; }

    public Uri Api => new(Url, "api");

    /// <summary>Gets or sets the status of the JSON endpoint.</summary>
    public int ApiStatus { get; set; } = 200;

    /// <summary>Gets or sets the body of the JSON endpoint instead of the cookie echo, when set.</summary>
    public string? ApiBody { get; set; }

    public string? ApiRetryAfter { get; set; }

    /// <summary>Gets or sets the PDF the <c>/doc.pdf</c> endpoint serves.</summary>
    public byte[] Document { get; set; } = [];

    public IReadOnlyList<(string Path, TimeSpan At)> Hits => [.. _hits];

    public static JsonApiSite Start()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new JsonApiSite(listener);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                _ = RespondAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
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
                var read = 0;
                while (read < buffer.Length)
                {
                    var count = await stream.ReadAsync(buffer.AsMemory(read), timeout.Token);
                    if (count == 0)
                    {
                        break;
                    }

                    read += count;
                    if (Encoding.ASCII.GetString(buffer, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        break;
                    }
                }

                if (read > 0)
                {
                    var lines = Encoding.ASCII.GetString(buffer, 0, read).Split("\r\n");
                    var path = lines[0].Split(' ') is [_, var target, ..] ? target : "/";
                    var cookie = lines.FirstOrDefault(line => line.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))?["Cookie:".Length..].Trim() ?? "";
                    await stream.WriteAsync(Respond(path, cookie), timeout.Token);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
            }
        }
    }

    private byte[] Respond(string path, string cookie)
    {
        if (path.StartsWith("/favicon", StringComparison.Ordinal))
        {
            return Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        }

        _hits.Enqueue((path, _clock.Elapsed));
        if (path.StartsWith("/api", StringComparison.Ordinal))
        {
            var body = ApiBody ?? $$"""{"cookie":"{{cookie}}","items":[1,2,3]}""";
            var retry = ApiRetryAfter is null ? "" : $"Retry-After: {ApiRetryAfter}\r\n";
            return Encoding.UTF8.GetBytes($"HTTP/1.1 {ApiStatus} Scripted\r\nContent-Type: application/json\r\n{retry}Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}");
        }

        if (path.StartsWith("/doc.pdf", StringComparison.Ordinal))
        {
            var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/pdf\r\nContent-Length: {Document.Length}\r\nConnection: close\r\n\r\n");
            return [.. header, .. Document];
        }

        const string Page = "<!doctype html><html><head><title>Shop</title></head><body>shop</body></html>";
        return Encoding.UTF8.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nSet-Cookie: session=abc123; Path=/\r\nCache-Control: no-store\r\nContent-Length: {Encoding.UTF8.GetByteCount(Page)}\r\nConnection: close\r\n\r\n{Page}");
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _loop;
        _stop.Dispose();
    }
}
