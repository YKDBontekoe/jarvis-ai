using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Jarvis.Agents.Speech;

/// <summary>One received WebSocket message: JSON text or binary audio.</summary>
public readonly record struct SocketMessage(bool IsText, byte[] Data)
{
    public string Text => Encoding.UTF8.GetString(Data);
}

/// <summary>
/// A client WebSocket with serialized sends and a background receive loop, so callers can stream audio in while
/// reading events out concurrently. Never logs payloads: they carry user speech and provider credentials.
/// </summary>
public sealed class SpeechSocket : IAsyncDisposable
{
    private readonly WebSocket _socket;
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly Channel<SocketMessage> _inbox = Channel.CreateUnbounded<SocketMessage>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _receive;

    public DateTimeOffset OpenedAt { get; } = DateTimeOffset.UtcNow;
    public WebSocketCloseStatus? CloseStatus => _socket.CloseStatus;
    public string? CloseDescription => _socket.CloseStatusDescription;
    public bool IsOpen => _socket.State == WebSocketState.Open;

    private SpeechSocket(WebSocket socket)
    {
        _socket = socket;
        _receive = ReceiveAsync();
    }

    /// <summary>Wraps an already-connected socket (tests use an in-memory pair).</summary>
    public static SpeechSocket Wrap(WebSocket socket) => new(socket);

    public static async Task<SpeechSocket> ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers,
        IReadOnlyList<string> subProtocols, CancellationToken cancellationToken, HttpMessageInvoker? invoker = null)
    {
        var client = new ClientWebSocket();
        foreach (var (name, value) in headers) client.Options.SetRequestHeader(name, value);
        foreach (var protocol in subProtocols) client.Options.AddSubProtocol(protocol);
        client.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        try
        {
            if (invoker is null) await client.ConnectAsync(uri, cancellationToken);
            else await client.ConnectAsync(uri, invoker, cancellationToken);
        }
        catch
        {
            client.Dispose();
            throw;
        }
        return new SpeechSocket(client);
    }

    public ValueTask SendJsonAsync(object payload, CancellationToken cancellationToken) =>
        SendAsync(JsonSerializer.SerializeToUtf8Bytes(payload, SpeechJson.Options), WebSocketMessageType.Text,
            cancellationToken);

    public ValueTask SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken) =>
        SendAsync(data, WebSocketMessageType.Binary, cancellationToken);

    private async ValueTask SendAsync(ReadOnlyMemory<byte> data, WebSocketMessageType type,
        CancellationToken cancellationToken)
    {
        await _send.WaitAsync(cancellationToken);
        try
        {
            if (_socket.State != WebSocketState.Open)
                throw new WebSocketException(WebSocketError.InvalidState, "The speech connection is closed.");
            await _socket.SendAsync(data, type, true, cancellationToken);
        }
        finally
        {
            _send.Release();
        }
    }

    public IAsyncEnumerable<SocketMessage> ReadAllAsync(CancellationToken cancellationToken) =>
        _inbox.Reader.ReadAllAsync(cancellationToken);

    public bool TryRead(out SocketMessage message) => _inbox.Reader.TryRead(out message);

    public async ValueTask CloseAsync(WebSocketCloseStatus status = WebSocketCloseStatus.NormalClosure)
    {
        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseOutputAsync(status, null, timeout.Token);
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException
                                              or ObjectDisposedException)
        {
            // Already gone.
        }
    }

    private async Task ReceiveAsync()
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var message = new ArrayBufferWriter<byte>();
        try
        {
            while (!_lifetime.IsCancellationRequested && _socket.State is WebSocketState.Open or WebSocketState.CloseSent)
            {
                var result = await _socket.ReceiveAsync(buffer.AsMemory(), _lifetime.Token);
                if (result.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer.AsSpan(0, result.Count));
                if (!result.EndOfMessage) continue;
                _inbox.Writer.TryWrite(new SocketMessage(result.MessageType == WebSocketMessageType.Text,
                    message.WrittenSpan.ToArray()));
                message.ResetWrittenCount();
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException
                                              or ObjectDisposedException)
        {
            // The connection ended; readers see the channel complete.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            _inbox.Writer.TryComplete();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync();
        await _lifetime.CancelAsync();
        try { await _receive.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (Exception) { /* abandoned */ }
        _socket.Dispose();
        _lifetime.Dispose();
        _send.Dispose();
    }
}

public static class SpeechJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };
}
