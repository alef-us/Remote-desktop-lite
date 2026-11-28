using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RemoteDesktop.Protocol;

public sealed record SignalMessage(string Kind, string Payload);
public sealed record RoomTicket(string RoomId, string HostToken, string ViewerToken, DateTimeOffset InvitationExpiresAt);

public interface ISignaling : IDisposable
{
    void Send(string kind, string payload);
    Task<SignalMessage> ReceiveAsync(CancellationToken ct);
}

public static class SignalingProtocol
{
    public const int MaxMessageBytes = 65536;
    public static readonly TimeSpan InvitationLifetime = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan ResumeLifetime = TimeSpan.FromMinutes(5);

    public static byte[] Encode(SignalMessage message)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(message);
        if (body.Length > MaxMessageBytes) throw new InvalidDataException("Signaling message is too large.");
        return body;
    }

    public static SignalMessage Decode(ReadOnlySpan<byte> body)
    {
        if (body.Length is <= 0 or > MaxMessageBytes) throw new InvalidDataException("Invalid signaling message size.");
        var message = JsonSerializer.Deserialize<SignalMessage>(body)
            ?? throw new InvalidDataException("Missing signaling message.");
        if (string.IsNullOrEmpty(message.Kind) || message.Payload is null)
            throw new InvalidDataException("Invalid signaling envelope.");
        return message;
    }

    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public static bool ValidToken(string? token) => token is { Length: 64 } && token.All(Uri.IsHexDigit);
    public static byte[] TokenHash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
    public static bool Matches(string? supplied, byte[] expectedHash) =>
        ValidToken(supplied) && CryptographicOperations.FixedTimeEquals(TokenHash(supplied!), expectedHash);
}
