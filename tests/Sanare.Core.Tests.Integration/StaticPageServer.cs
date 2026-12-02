using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Sanare.Core.Tests.Integration;

/// <summary>Serves one HTML page on a loopback port. <see cref="Html"/> can be swapped to simulate the site changing.</summary>
internal sealed class StaticPageServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    private StaticPageServer(TcpListener listener, string html)
    {
        _listener = listener;
        Url = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        Html = html;
        _loop = AcceptLoopAsync();
    }

    public Uri Url { get; }

    public string Html { get; set; }

    /// <summary>Starts a server whose page carries only <paramref name="title"/>.</summary>
    public static StaticPageServer StartWithTitle(string title) =>
        Start($"<!doctype html><html><head><title>{title}</title></head><body>hi</body></html>");

    public static StaticPageServer Start(string html)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new StaticPageServer(listener, html);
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

    // Chromium opens preconnect sockets that never send a request, so each client is served independently
    // with a bounded read rather than blocking the accept loop.
    private async Task RespondAsync(TcpClient client)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var stream = client.GetStream();
                if (await stream.ReadAsync(new byte[4096], timeout.Token) > 0)
                {
                    await stream.WriteAsync(Response(Html), timeout.Token);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
            }
        }
    }

    private static byte[] Response(string html) => Encoding.UTF8.GetBytes(
        $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {Encoding.UTF8.GetByteCount(html)}\r\nConnection: close\r\n\r\n{html}");

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _loop;
        _stop.Dispose();
    }
}
