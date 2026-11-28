using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RemoteDesktop.Transport;

/// <summary>Spike-only signaling: newline-delimited "kind|payload" messages over a local TCP connection.</summary>
public sealed class Signaling : IDisposable
{
    private readonly TcpClient _client;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly object _writeLock = new();

    private Signaling(TcpClient client)
    {
        _client = client;
        var stream = client.GetStream();
        _reader = new StreamReader(stream, Encoding.UTF8);
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
    }

    public static async Task<Signaling> AcceptAsync(int port, CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        try
        {
            return new Signaling(await listener.AcceptTcpClientAsync(ct));
        }
        finally
        {
            listener.Stop();
        }
    }

    public static async Task<Signaling> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var client = new TcpClient();
        await client.ConnectAsync(host, port, ct);
        return new Signaling(client);
    }

    public void Send(string kind, string payload)
    {
        lock (_writeLock) _writer.WriteLine(kind + "|" + payload.Replace("\r", "").Replace("\n", ""));
    }

    public async Task<(string Kind, string Payload)?> ReceiveAsync(CancellationToken ct)
    {
        var line = await _reader.ReadLineAsync(ct);
        if (line is null) return null;
        int i = line.IndexOf('|');
        return i < 0 ? (line, "") : (line[..i], line[(i + 1)..]);
    }

    public void Dispose() => _client.Dispose();
}
