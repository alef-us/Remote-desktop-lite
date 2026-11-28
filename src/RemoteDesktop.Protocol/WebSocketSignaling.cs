using System.Net.WebSockets;

namespace RemoteDesktop.Protocol;

/// <summary>Bounded JSON messages over an authenticated WebSocket; owns the socket.</summary>
public sealed class WebSocketSignaling(WebSocket socket) : ISignaling
{
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private int _disposed;

    public void Send(string kind, string payload)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { SendAsync(kind, payload, timeout.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException ex) { throw new IOException("WebSocket signaling send timed out.", ex); }
    }

    public async Task SendAsync(string kind, string payload, CancellationToken ct)
    {
        byte[] body = SignalingProtocol.Encode(new(kind, payload));
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await socket.SendAsync(body.AsMemory(), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException)
        {
            throw new IOException("WebSocket signaling send failed.", ex);
        }
        finally { _sendLock.Release(); }
    }

    public async Task<SignalMessage> ReceiveAsync(CancellationToken ct)
    {
        using var body = new MemoryStream();
        byte[] buffer = new byte[4096];
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) throw new EndOfStreamException("Signaling peer closed.");
                if (result.MessageType != WebSocketMessageType.Text) throw new InvalidDataException("Expected text signaling.");
                if (body.Length + result.Count > SignalingProtocol.MaxMessageBytes)
                    throw new InvalidDataException("Signaling message is too large.");
                body.Write(buffer, 0, result.Count);
                if (result.EndOfMessage) return SignalingProtocol.Decode(body.GetBuffer().AsSpan(0, (int)body.Length));
            }
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException)
        {
            throw new IOException("WebSocket signaling connection closed.", ex);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        socket.Abort();
        socket.Dispose();
    }
}
