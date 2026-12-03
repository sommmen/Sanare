using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sanare.Core.Browser;

/// <summary>A minimal WebDriver BiDi client: one command at a time over one socket, events ignored.</summary>
internal sealed class BiDiConnection : IAsyncDisposable
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);

    private readonly ClientWebSocket _socket;
    private int _nextId;

    private BiDiConnection(ClientWebSocket socket) => _socket = socket;

    /// <summary>Connects to the browser's BiDi socket and creates the browser's single session.</summary>
    /// <exception cref="InvalidOperationException">The browser refused to create a session, for example because another client holds it.</exception>
    public static async Task<BiDiConnection> OpenSessionAsync(Uri endpoint, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        var connection = new BiDiConnection(socket);
        try
        {
            await socket.ConnectAsync(new UriBuilder(endpoint) { Query = string.Empty }.Uri, cancellationToken).ConfigureAwait(false);
            await connection.SendAsync("session.new", new JsonObject { ["capabilities"] = new JsonObject() }, cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Sends <paramref name="method"/> and returns its <c>result</c>.</summary>
    /// <exception cref="InvalidOperationException">The browser answered with an error.</exception>
    public async Task<JsonNode?> SendAsync(string method, JsonObject parameters, CancellationToken cancellationToken)
    {
        var id = ++_nextId;
        var command = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CommandTimeout);

        await _socket.SendAsync(Encoding.UTF8.GetBytes(command.ToJsonString()), WebSocketMessageType.Text, true, timeout.Token).ConfigureAwait(false);
        while (true)
        {
            var message = JsonNode.Parse(await ReceiveAsync(timeout.Token).ConfigureAwait(false));
            if (message?["id"]?.GetValue<int>() != id)
            {
                continue;
            }

            return message["type"]?.GetValue<string>() == "success"
                ? message["result"]
                : throw new InvalidOperationException($"WebDriver BiDi {method} failed: {message["error"]}: {message["message"]}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_socket.State == WebSocketState.Open)
        {
            try
            {
                await SendAsync("session.end", new JsonObject(), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or WebSocketException or OperationCanceledException)
            {
            }
        }

        _socket.Dispose();
    }

    private async Task<string> ReceiveAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        ValueWebSocketReceiveResult result;
        do
        {
            result = await _socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
            }

            message.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
    }
}
