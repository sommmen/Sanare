using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Sanare.Core.Tests.Unit.Browser;

/// <summary>A scripted DevTools endpoint: it answers <c>/json/version</c>, accepts one WebSocket and lets a test push events and read the commands it receives.</summary>
internal sealed class FakeCdpBrowser : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Channel<JsonDocument> _received = Channel.CreateUnbounded<JsonDocument>();
    private readonly TaskCompletionSource<WebSocket> _socket = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly ConcurrentQueue<Task> _readers = new();

    public FakeCdpBrowser()
    {
        Port = Sanare.Core.Browser.DevTools.FreeLoopbackPort();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        _loop = AcceptAsync();
    }

    public int Port { get; }

    public async Task PushAsync(string json)
    {
        var socket = await _socket.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, _stop.Token);
    }

    public async Task<JsonElement> NextCommandAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        return (await _received.Reader.ReadAsync(timeout.Token)).RootElement;
    }

    public async Task<bool> ReceivesNothingAsync(TimeSpan period)
    {
        try
        {
            await _received.Reader.WaitToReadAsync(_stop.Token).AsTask().WaitAsync(period);
            return false;
        }
        catch (TimeoutException)
        {
            return true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Close();
        await _loop;
        await Task.WhenAll(_readers);
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            if (context.Request.IsWebSocketRequest)
            {
                _readers.Enqueue(ReadAsync(context));
                continue;
            }

            try
            {
                var body = Encoding.UTF8.GetBytes($$"""{"Browser":"Lightpanda/1.0","webSocketDebuggerUrl":"ws://127.0.0.1:{{Port}}/"}""");
                await context.Response.OutputStream.WriteAsync(body, _stop.Token);
                context.Response.Close();
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or OperationCanceledException)
            {
            }
        }
    }

    private async Task ReadAsync(HttpListenerContext context)
    {
        WebSocket? socket = null;
        try
        {
            socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
            _socket.TrySetResult(socket);
            var buffer = new byte[16 * 1024];
            while (socket.State == WebSocketState.Open)
            {
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer.AsMemory(), _stop.Token);
                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                _received.Writer.TryWrite(JsonDocument.Parse(message.ToArray()));
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or HttpListenerException or ObjectDisposedException)
        {
        }
        finally
        {
            socket?.Dispose();
        }
    }
}
