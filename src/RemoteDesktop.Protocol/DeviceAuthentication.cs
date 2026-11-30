using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RemoteDesktop.Protocol;

public interface IDeviceSigner
{
    string PublicKey { get; }
    string Sign(byte[] transcript);
}

public sealed record DeviceHello(int Version, string PublicKey, string Name, string Nonce, bool Pair,
    string SessionId, string ResumeHash, bool Automatic = false);
public sealed record DeviceChallenge(string PublicKey, string Name, string Nonce);
public sealed record DeviceProof(string Signature);
public sealed record SignedDescription(string Description, string Signature);
public sealed record DeviceRegistration(string PublicKey, string[] ViewerKeys);
public sealed record RoutingRequest(string PublicKey);
public sealed record RoutingChallenge(string Nonce);
public sealed record RoutingProof(string PublicKey, string Nonce, string Signature);
public sealed record ViewerRoute(string RoomId, string ViewerToken);

public static class DeviceAuthentication
{
    public const int Version = 1;
    public const string Access = "view-control";
    public static bool ValidName(string? name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 80 &&
        !name.Any(character => char.IsControl(character) ||
            char.GetUnicodeCategory(character) == System.Globalization.UnicodeCategory.Format);

    public static T Read<T>(SignalMessage message, string kind)
    {
        if (message.Kind == "denied") throw new DeviceAuthenticationException("Peer declined authentication or pairing.");
        if (message.Kind != kind || message.Payload.Length > 16384)
            throw new DeviceAuthenticationException("Unexpected identity protocol message.");
        return JsonSerializer.Deserialize<T>(message.Payload)
            ?? throw new DeviceAuthenticationException("Missing identity protocol message.");
    }

    public static void Send<T>(ISignaling signaling, string kind, T message) =>
        signaling.Send(kind, JsonSerializer.Serialize(message));

    public static string Fingerprint(string publicKey)
    {
        using var key = Import(publicKey);
        return Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));
    }

    public static void Validate(DeviceHello hello)
    {
        if (hello.Version != Version || !SignalingProtocol.ValidToken(hello.Nonce) ||
            !ValidName(hello.Name) ||
            hello.SessionId is null || (hello.SessionId.Length != 0 && !Guid.TryParseExact(hello.SessionId, "N", out _)) ||
            !SignalingProtocol.ValidToken(hello.ResumeHash) || (hello.Pair && (hello.SessionId.Length != 0 || hello.Automatic)))
            throw new DeviceAuthenticationException("Invalid device request.");
        using var key = Import(hello.PublicKey);
    }

    public static void Validate(DeviceChallenge challenge)
    {
        if (!SignalingProtocol.ValidToken(challenge.Nonce) ||
            !ValidName(challenge.Name))
            throw new DeviceAuthenticationException("Invalid device challenge.");
        using var key = Import(challenge.PublicKey);
    }

    private static ECDsa Import(string publicKey)
    {
        if (publicKey is null || publicKey.Length > 200)
            throw new DeviceAuthenticationException("Invalid device public key.");
        try
        {
            byte[] bytes = Convert.FromBase64String(publicKey);
            var key = ECDsa.Create();
            try
            {
                key.ImportSubjectPublicKeyInfo(bytes, out int read);
                if (read != bytes.Length || key.KeySize != 256 ||
                    key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value ||
                    Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()) != publicKey)
                    throw new DeviceAuthenticationException("Expected a canonical P-256 public key.");
                return key;
            }
            catch { key.Dispose(); throw; }
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            throw new DeviceAuthenticationException("Invalid device public key.", ex);
        }
    }

    public static byte[] Transcript(params string[] fields)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write("RemoteDesktopLite.DeviceAuth.v1");
        writer.Write(fields.Length);
        foreach (string field in fields) writer.Write(field);
        writer.Flush();
        return stream.ToArray();
    }

    public static byte[] Introduction(DeviceHello hello, DeviceChallenge challenge, string purpose) =>
        Transcript(purpose, Version.ToString(System.Globalization.CultureInfo.InvariantCulture), hello.PublicKey,
            challenge.PublicKey, hello.Nonce, challenge.Nonce, hello.Pair ? "pair" : "session",
            hello.SessionId, hello.ResumeHash, Access, hello.Automatic ? "automatic-request" : "consent-request", hello.Name, challenge.Name);

    public static byte[] RoutingTranscript(string hostId, string viewerKey, string nonce) =>
        Transcript("routing-viewer", hostId, viewerKey, nonce);

    public static void Verify(string publicKey, byte[] transcript, string signature)
    {
        using var key = Import(publicKey);
        try
        {
            byte[] bytes = Convert.FromBase64String(signature);
            if (bytes.Length != 64 || !key.VerifyData(transcript, bytes, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                throw new DeviceAuthenticationException("Device signature verification failed.");
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentNullException)
        {
            throw new DeviceAuthenticationException("Invalid device signature.", ex);
        }
    }
}

public sealed class DeviceAuthenticationException : IOException
{
    public DeviceAuthenticationException(string message) : base(message) { }
    public DeviceAuthenticationException(string message, Exception inner) : base(message, inner) { }
}

public sealed class ConnectionAuthentication(IDeviceSigner signer, DeviceHello hello, DeviceChallenge challenge, bool host)
{
    public string PeerKey => host ? hello.PublicKey : challenge.PublicKey;
    public string PeerName => host ? hello.Name : challenge.Name;
    public string PeerId => DeviceAuthentication.Fingerprint(PeerKey);
    public bool RequestsAutomatic => hello.Automatic;
    public byte[] Context { get; } = DeviceAuthentication.Introduction(hello, challenge, "connection");

    private byte[] DescriptionTranscript(string role, string description, string offer, string grant) =>
        DeviceAuthentication.Transcript("sdp-" + role, Convert.ToBase64String(Context), grant, offer, description);

    public SignedDescription SignDescription(string description, string offer, string grant) =>
        new(description, signer.Sign(DescriptionTranscript(host ? "host" : "viewer", description, offer, grant)));

    public string VerifyDescription(SignedDescription description, string offer, string grant)
    {
        DeviceAuthentication.Verify(PeerKey,
            DescriptionTranscript(host ? "viewer" : "host", description.Description, offer, grant), description.Signature);
        return description.Description;
    }

    public string SignActivation(string offer, string answer, string grant) =>
        signer.Sign(DeviceAuthentication.Transcript("activate-host", Convert.ToBase64String(Context), grant, offer, answer));

    public void VerifyActivation(string signature, string offer, string answer, string grant) =>
        DeviceAuthentication.Verify(PeerKey,
            DeviceAuthentication.Transcript("activate-host", Convert.ToBase64String(Context), grant, offer, answer), signature);
}
