using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;

namespace Missum.App.Services;

/// <summary>
/// Minimal Chrome DevTools Protocol client for one target of the Missum browser (a page or the browser itself):
/// JSON commands over the target's local WebSocket, answers matched by id. Events reach <see cref="EventReceived"/>
/// (only a domain someone enabled sends them, such as Network while a page is searched).
/// </summary>
internal sealed class ComputerCdpConnection : IAsyncDisposable
{
    private readonly ClientWebSocket _socket = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _receiver;
    private int _nextId;

    public bool IsOpen => _socket.State == WebSocketState.Open && _receiver is { IsCompleted: false };

    /// <summary>Protocol events (method and params), raised on the receiving thread: handlers must be quick.</summary>
    public event Action<string, JsonElement>? EventReceived;

    public static async Task<ComputerCdpConnection> ConnectAsync(Uri webSocketUrl, CancellationToken cancellationToken)
    {
        if (!webSocketUrl.IsLoopback) throw new InvalidOperationException("Computer-Use verbindet sich nur mit einem lokalen Browser.");
        var connection = new ComputerCdpConnection();
        connection._socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        await connection._socket.ConnectAsync(webSocketUrl, cancellationToken).ConfigureAwait(false);
        connection._receiver = Task.Run(connection.ReceiveAsync, CancellationToken.None);
        return connection;
    }

    /// <summary>Sends one command and returns its result object; a protocol error becomes an exception.</summary>
    public async Task<JsonElement> SendAsync(string method, object? parameters, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextId);
        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = answer;
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters ?? new { } });
            await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false); }
            finally { _sendGate.Release(); }
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            try { return await answer.Task.WaitAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Der Browser hat auf {method} nicht innerhalb von {timeout.TotalSeconds:0} Sekunden geantwortet.");
            }
        }
        finally { _pending.TryRemove(id, out _); }
    }

    private async Task ReceiveAsync()
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (_socket.State == WebSocketState.Open && !_lifetime.IsCancellationRequested)
            {
                var read = await _socket.ReceiveAsync(buffer, _lifetime.Token).ConfigureAwait(false);
                if (read.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, read.Count);
                if (!read.EndOfMessage) continue;
                Dispatch(message.GetBuffer().AsSpan(0, (int)message.Length));
                message.SetLength(0);
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            foreach (var pending in _pending.Values)
                pending.TrySetException(new InvalidOperationException("Die Verbindung zum Browser wurde getrennt."));
        }
    }

    private void Dispatch(ReadOnlySpan<byte> json)
    {
        using var document = JsonDocument.Parse(json.ToArray());
        var root = document.RootElement;
        if (!root.TryGetProperty("id", out var idValue))
        {
            if (EventReceived is { } handler && root.TryGetProperty("method", out var method) && method.GetString() is { } name)
                handler(name, root.TryGetProperty("params", out var parameters) ? parameters.Clone() : default);
            return;
        }
        if (!idValue.TryGetInt32(out var id) || !_pending.TryGetValue(id, out var answer)) return;
        if (root.TryGetProperty("error", out var error))
        {
            var text = error.TryGetProperty("message", out var message) ? message.GetString() : error.GetRawText();
            answer.TrySetException(new InvalidOperationException("Browserfehler: " + text));
            return;
        }
        answer.TrySetResult(root.TryGetProperty("result", out var result) ? result.Clone() : default);
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var close = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, close.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException) { }
        if (_receiver is not null) await Task.WhenAny(_receiver, Task.Delay(2000)).ConfigureAwait(false);
        _socket.Dispose();
        _lifetime.Dispose();
        _sendGate.Dispose();
    }
}
