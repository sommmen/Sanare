using System.Collections.Concurrent;
using System.Text.Json;

namespace Sanare.ScriptHost;

/// <summary>Asks the host application, over the host's own standard streams, about every script HTTP call.</summary>
internal sealed class StdioHttpGate(TextReader input, TextWriter output) : IHttpGate
{
    private readonly ConcurrentDictionary<int, TaskCompletionSource<string?>> _pending = new();
    private readonly Lock _start = new();
    private Task? _reader;
    private int _nextId;
    private volatile bool _ended;

    public Task<string?> AdmitAsync(Uri url, CancellationToken cancellationToken) =>
        ExchangeAsync(id => new HttpMessage(id, HttpMessage.Admit, url.AbsoluteUri), cancellationToken);

    public Task<string?> ReportAsync(Uri url, int status, IReadOnlyDictionary<string, string> headers, string text, CancellationToken cancellationToken) =>
        ExchangeAsync(id => new HttpMessage(id, HttpMessage.Report, url.AbsoluteUri, status, headers, text), cancellationToken);

    private async Task<string?> ExchangeAsync(Func<int, HttpMessage> message, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextId);
        var reply = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = reply;
        try
        {
            lock (_start)
            {
                _reader ??= Task.Run(ReadRepliesAsync, CancellationToken.None);
            }

            await output.WriteLineAsync(ScriptProtocol.HttpMarker + JsonSerializer.Serialize(message(id))).ConfigureAwait(false);
            if (_ended && _pending.TryRemove(id, out var lost))
            {
                lost.TrySetException(new IOException("The host application stopped answering script HTTP calls."));
            }

            return await reply.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task ReadRepliesAsync()
    {
        try
        {
            while (await input.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                HttpReply? reply;
                try
                {
                    reply = JsonSerializer.Deserialize<HttpReply>(line);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (reply is not null && _pending.TryRemove(reply.Id, out var waiting))
                {
                    waiting.TrySetResult(reply.Blocked);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
        }
        finally
        {
            _ended = true;
            foreach (var id in _pending.Keys.ToArray())
            {
                if (_pending.TryRemove(id, out var waiting))
                {
                    waiting.TrySetException(new IOException("The host application stopped answering script HTTP calls."));
                }
            }
        }
    }
}
