using System.Net.WebSockets;
using System.Text;

namespace SplashDown.Cloud.Live;

/// <summary>
/// Minimal WebSocket abstraction for the Gemini Live API so tests can run
/// fully offline with a fake. Implementations must never put credentials in
/// the URI; the API key travels only in a request header.
/// </summary>
public interface ILiveWebSocket : IAsyncDisposable
{
    WebSocketState State { get; }

    WebSocketCloseStatus? CloseStatus { get; }

    string? CloseStatusDescription { get; }

    void SetRequestHeader(string name, string value);

    Task ConnectAsync(Uri uri, CancellationToken ct);

    Task SendTextAsync(string text, CancellationToken ct);

    /// <summary>Returns the next text/binary message, or null on close.</summary>
    Task<string?> ReceiveTextAsync(CancellationToken ct);

    Task CloseAsync(CancellationToken ct);
}

/// <summary>
/// Real <see cref="ClientWebSocket"/> transport. Text and binary messages are
/// decoded as UTF-8; close frames return null.
/// </summary>
public sealed class ClientWebSocketTransport : ILiveWebSocket
{
    private readonly ClientWebSocket _socket = new();

    public WebSocketState State => _socket.State;

    public WebSocketCloseStatus? CloseStatus => _socket.CloseStatus;

    public string? CloseStatusDescription => _socket.CloseStatusDescription;

    public void SetRequestHeader(string name, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _socket.Options.SetRequestHeader(name, value ?? string.Empty);
    }

    public Task ConnectAsync(Uri uri, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return _socket.ConnectAsync(uri, ct);
    }

    public async Task SendTextAsync(string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(text);
        var bytes = Encoding.UTF8.GetBytes(text);
        await _socket
            .SendAsync(
                new ArraySegment<byte>(bytes),
                WebSocketMessageType.Text,
                endOfMessage: true,
                ct)
            .ConfigureAwait(false);
    }

    public async Task<string?> ReceiveTextAsync(CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var stream = new MemoryStream();

        while (true)
        {
            var result = await _socket
                .ReceiveAsync(new ArraySegment<byte>(buffer), ct)
                .ConfigureAwait(false);

            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            // Accept both text and binary frames; both carry UTF-8 JSON.
            stream.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                break;
            }
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public async Task CloseAsync(CancellationToken ct)
    {
        try
        {
            if (State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await _socket
                    .CloseAsync(WebSocketCloseStatus.NormalClosure, "closing", ct)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (
            ex is WebSocketException
                or OperationCanceledException
                or ObjectDisposedException)
        {
            // Peer already disconnected; nothing to clean up.
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await CloseAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Disposal is best-effort.
        }

        _socket.Dispose();
    }
}
