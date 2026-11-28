using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text.Json;
using RemoteDesktop.Protocol;

namespace RemoteDesktop.Transport;

/// <summary>Length-prefixed, bounded JSON over TCP. Plaintext: isolated LAN prototype only.</summary>
public sealed class TcpSignaling : ISignaling
{
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly object _writeLock = new();

    public TcpSignaling(TcpClient client)
    {
        _client = client;
        _client.NoDelay = true;
        _stream = client.GetStream();
        _stream.WriteTimeout = 3000;
    }

    public static async Task<TcpSignaling> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(host, port, ct);
            return new TcpSignaling(client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public void Send(string kind, string payload)
    {
        byte[] body = SignalingProtocol.Encode(new(kind, payload));
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, body.Length);
        lock (_writeLock)
        {
            try
            {
                _stream.Write(header);
                _stream.Write(body);
            }
            catch (ObjectDisposedException ex) { throw new IOException("Signaling connection closed.", ex); }
        }
    }

    public async Task<SignalMessage> ReceiveAsync(CancellationToken ct)
    {
        try
        {
            byte[] header = new byte[4];
            await _stream.ReadExactlyAsync(header, ct);
            int length = BinaryPrimitives.ReadInt32BigEndian(header);
            if (length is <= 0 or > SignalingProtocol.MaxMessageBytes) throw new InvalidDataException("Invalid signaling message size.");
            byte[] body = new byte[length];
            await _stream.ReadExactlyAsync(body, ct);
            return SignalingProtocol.Decode(body);
        }
        catch (ObjectDisposedException ex) { throw new IOException("Signaling connection closed.", ex); }
    }

    public void Dispose() => _client.Dispose();
}
