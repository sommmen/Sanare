using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Sanare.Core.Tests.Integration;

/// <summary>Serves one HTML page on a loopback port, or a page per path through <see cref="PageFor"/>. <see cref="Html"/> and <see cref="PageFor"/> can be swapped to simulate the site changing.</summary>
internal sealed class StaticPageServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly Lock _log = new();
    private readonly List<string> _requests = [];

    private StaticPageServer(TcpListener listener, string html)
    {
        _listener = listener;
        Url = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        Html = html;
        _loop = AcceptLoopAsync();
    }

    public Uri Url { get; }

    public string Html { get; set; }

    /// <summary>Gets the paths of the requests read so far, in arrival order; a connection that never sent a request line is not listed.</summary>
    public IReadOnlyList<string> Requests
    {
        get
        {
            lock (_log)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>Gets how many requests have been read so far.</summary>
    public int RequestCount
    {
        get
        {
            lock (_log)
            {
                return _requests.Count;
            }
        }
    }

    /// <summary>Gets or sets a function from the request path (such as <c>/tablets/3</c>) to the page to serve; <see cref="Html"/> is served when it is not set.</summary>
    public Func<string, string>? PageFor { get; set; }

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
                var buffer = new byte[4096];
                var read = await stream.ReadAsync(buffer, timeout.Token);
                if (read > 0)
                {
                    var path = RequestPath(buffer.AsSpan(0, read));
                    lock (_log)
                    {
                        _requests.Add(path);
                    }

                    await stream.WriteAsync(Response(PageFor?.Invoke(path) ?? Html), timeout.Token);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
            }
        }
    }

    private static string RequestPath(ReadOnlySpan<byte> request)
    {
        var line = Encoding.ASCII.GetString(request).Split("\r\n", 2)[0].Split(' ');
        return line.Length > 1 ? line[1] : "/";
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
