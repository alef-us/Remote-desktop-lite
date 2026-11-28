using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text.Json;

namespace RemoteDesktop.Transport;

public sealed record SignalMessage(string Kind, string Payload);

/// <summary>Length-prefixed, bounded JSON over TCP. Plaintext: isolated LAN prototype only.</summary>
public sealed class Signaling : IDisposable
{
    private const int MaxMessageBytes = 65536;
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly object _writeLock = new();

    public Signaling(TcpClient client)
    {
        _client = client;
        _client.NoDelay = true;
        _stream = client.GetStream();
        _stream.WriteTimeout = 3000;
    }

    public static async Task<Signaling> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(host, port, ct);
            return new Signaling(client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public void Send(string kind, string payload)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new SignalMessage(kind, payload));
        if (body.Length > MaxMessageBytes) throw new InvalidDataException("Signaling message is too large.");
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
            if (length is <= 0 or > MaxMessageBytes) throw new InvalidDataException("Invalid signaling message size.");
            byte[] body = new byte[length];
            await _stream.ReadExactlyAsync(body, ct);
            var message = JsonSerializer.Deserialize<SignalMessage>(body)
                ?? throw new InvalidDataException("Missing signaling message.");
            if (string.IsNullOrEmpty(message.Kind) || message.Payload is null)
                throw new InvalidDataException("Invalid signaling envelope.");
            return message;
        }
        catch (ObjectDisposedException ex) { throw new IOException("Signaling connection closed.", ex); }
    }

    public void Dispose() => _client.Dispose();
}
