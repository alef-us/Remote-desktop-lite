using System.Security.Cryptography;
using System.Text;
using RemoteDesktop.Protocol;

namespace RemoteDesktop.Transport;

public sealed record AuthenticatedRequest(ConnectionAuthentication Authentication, SessionCredentials Credentials, bool Paired);

public static class DeviceSession
{
    private static string ResumeHash(SessionCredentials credentials) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credentials.Secret)));

    public static async Task<AuthenticatedRequest> AcceptAsync(ISignaling signal, SignalMessage initial, DeviceIdentity identity,
        Func<string, string, bool> confirmPair, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(SignalingProtocol.InvitationLifetime);
        var hello = DeviceAuthentication.Read<DeviceHello>(initial, "identity");
        DeviceAuthentication.Validate(hello);
        if (hello.PublicKey == identity.PublicKey) throw new DeviceAuthenticationException("Cannot pair or connect to the same identity.");
        var challenge = new DeviceChallenge(identity.PublicKey, Environment.MachineName, SignalingProtocol.NewToken());
        DeviceAuthentication.Send(signal, "challenge", challenge);
        var proof = DeviceAuthentication.Read<DeviceProof>(await signal.ReceiveAsync(deadline.Token), "viewer-proof");
        DeviceAuthentication.Verify(hello.PublicKey, DeviceAuthentication.Introduction(hello, challenge, "viewer-proof"), proof.Signature);
        DeviceAuthentication.Send(signal, "host-proof", new DeviceProof(identity.Sign(
            DeviceAuthentication.Introduction(hello, challenge, "host-proof"))));
        if (hello.Pair)
        {
            if (!confirmPair(hello.PublicKey, hello.Name)) throw new DeviceAuthenticationException("Host declined pairing.");
            deadline.Token.ThrowIfCancellationRequested();
            DeviceAuthentication.Send(signal, "host-pair", new DeviceProof(identity.Sign(
                DeviceAuthentication.Introduction(hello, challenge, "host-pair"))));
            var confirm = DeviceAuthentication.Read<DeviceProof>(await signal.ReceiveAsync(deadline.Token), "viewer-pair");
            DeviceAuthentication.Verify(hello.PublicKey, DeviceAuthentication.Introduction(hello, challenge, "viewer-pair"), confirm.Signature);
            identity.Pair(hello.PublicKey, hello.Name, confirmed: false);
            DeviceAuthentication.Send(signal, "pair-complete", new DeviceProof(identity.Sign(
                DeviceAuthentication.Introduction(hello, challenge, "pair-complete"))));
            var acknowledged = DeviceAuthentication.Read<DeviceProof>(await signal.ReceiveAsync(deadline.Token), "viewer-complete");
            DeviceAuthentication.Verify(hello.PublicKey, DeviceAuthentication.Introduction(hello, challenge, "viewer-complete"), acknowledged.Signature);
            identity.ConfirmPair(hello.PublicKey);
            DeviceAuthentication.Send(signal, "pair-ready", new DeviceProof(identity.Sign(
                DeviceAuthentication.Introduction(hello, challenge, "pair-ready"))));
        }
        var credentials = DeviceAuthentication.Read<SessionCredentials>(await signal.ReceiveAsync(deadline.Token), "hello");
        if (credentials.SessionId != hello.SessionId || credentials.Secret is null ||
            (credentials.SessionId.Length == 0 ? credentials.Secret.Length != 0 : !SignalingProtocol.ValidToken(credentials.Secret)) ||
            ResumeHash(credentials) != hello.ResumeHash)
            throw new DeviceAuthenticationException("Session credentials do not match authenticated request.");
        return new(new ConnectionAuthentication(identity, hello, challenge, true), credentials, identity.Find(hello.PublicKey)?.Confirmed == true);
    }

    public static async Task<ConnectionAuthentication> ConnectAsync(ISignaling signal, DeviceIdentity identity,
        SessionCredentials credentials, bool pair, string? expectedHost,
        Func<string, string, bool> confirmPair, CancellationToken ct, bool automatic = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(SignalingProtocol.InvitationLifetime);
        var hello = new DeviceHello(DeviceAuthentication.Version, identity.PublicKey, Environment.MachineName,
            SignalingProtocol.NewToken(), pair, credentials.SessionId, ResumeHash(credentials), automatic);
        DeviceAuthentication.Send(signal, "identity", hello);
        var challenge = DeviceAuthentication.Read<DeviceChallenge>(await signal.ReceiveAsync(deadline.Token), "challenge");
        DeviceAuthentication.Validate(challenge);
        if (challenge.PublicKey == identity.PublicKey || (expectedHost != null && challenge.PublicKey != expectedHost))
            throw new DeviceAuthenticationException("Host identity does not match the selected trusted device.");
        DeviceAuthentication.Send(signal, "viewer-proof", new DeviceProof(identity.Sign(
            DeviceAuthentication.Introduction(hello, challenge, "viewer-proof"))));
        var proof = DeviceAuthentication.Read<DeviceProof>(await signal.ReceiveAsync(deadline.Token), "host-proof");
        DeviceAuthentication.Verify(challenge.PublicKey, DeviceAuthentication.Introduction(hello, challenge, "host-proof"), proof.Signature);
        if (pair)
        {
            var confirm = DeviceAuthentication.Read<DeviceProof>(await signal.ReceiveAsync(deadline.Token), "host-pair");
            DeviceAuthentication.Verify(challenge.PublicKey, DeviceAuthentication.Introduction(hello, challenge, "host-pair"), confirm.Signature);
            if (!confirmPair(challenge.PublicKey, challenge.Name)) throw new DeviceAuthenticationException("Viewer declined pairing.");
            deadline.Token.ThrowIfCancellationRequested();
            DeviceAuthentication.Send(signal, "viewer-pair", new DeviceProof(identity.Sign(
                DeviceAuthentication.Introduction(hello, challenge, "viewer-pair"))));
            var complete = DeviceAuthentication.Read<DeviceProof>(await signal.ReceiveAsync(deadline.Token), "pair-complete");
            DeviceAuthentication.Verify(challenge.PublicKey, DeviceAuthentication.Introduction(hello, challenge, "pair-complete"), complete.Signature);
            identity.Pair(challenge.PublicKey, challenge.Name, confirmed: false);
            DeviceAuthentication.Send(signal, "viewer-complete", new DeviceProof(identity.Sign(
                DeviceAuthentication.Introduction(hello, challenge, "viewer-complete"))));
            var ready = DeviceAuthentication.Read<DeviceProof>(await signal.ReceiveAsync(deadline.Token), "pair-ready");
            DeviceAuthentication.Verify(challenge.PublicKey, DeviceAuthentication.Introduction(hello, challenge, "pair-ready"), ready.Signature);
            identity.ConfirmPair(challenge.PublicKey);
        }
        signal.Send("hello", System.Text.Json.JsonSerializer.Serialize(credentials));
        return new ConnectionAuthentication(identity, hello, challenge, false);
    }
}
