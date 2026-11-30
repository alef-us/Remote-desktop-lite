using System.Drawing;
using System.Security.Cryptography;
using RemoteDesktop.Protocol;

namespace RemoteDesktop.Transport;

public sealed record SessionCredentials(string SessionId, string Secret);
public sealed record SessionGrant(SessionCredentials Credentials, int Left, int Top, int Width, int Height);

/// <summary>Host-owned, memory-only consent. Called on the host UI thread, independently of its UI.</summary>
public sealed class SessionPermission
{
    private readonly TimeProvider _time;
    private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);
    private long _disconnectedAt;
    private bool _revoked;

    public static readonly TimeSpan ResumeWindow = SignalingProtocol.ResumeLifetime;
    public string SessionId { get; } = Guid.NewGuid().ToString("N");
    public Rectangle MonitorBounds { get; }
    public string? DeviceId { get; }
    public bool Active { get; private set; }
    public bool Expired => _revoked || (!Active && _time.GetElapsedTime(_disconnectedAt) >= ResumeWindow);

    public SessionPermission(Rectangle monitorBounds, TimeProvider? time = null, string? deviceId = null)
    {
        MonitorBounds = monitorBounds;
        DeviceId = deviceId;
        _time = time ?? TimeProvider.System;
        _disconnectedAt = _time.GetTimestamp();
    }

    public SessionGrant Grant => new(new(SessionId, Convert.ToHexString(_secret)),
        MonitorBounds.Left, MonitorBounds.Top, MonitorBounds.Width, MonitorBounds.Height);

    public bool CanResume(SessionCredentials credentials)
    {
        if (Expired || Active || credentials.SessionId != SessionId ||
            credentials.Secret is null || credentials.Secret.Length != 64)
            return false;
        Span<byte> supplied = stackalloc byte[32];
        return Convert.FromHexString(credentials.Secret, supplied, out _, out int written) == System.Buffers.OperationStatus.Done && written == 32 &&
            CryptographicOperations.FixedTimeEquals(_secret, supplied);
    }

    public bool CanResume(SessionCredentials credentials, string? deviceId) =>
        deviceId == DeviceId && CanResume(credentials);

    public bool Activate(SessionCredentials credentials)
    {
        if (!CanResume(credentials)) return false;
        Active = true;
        return true;
    }

    public void Suspend()
    {
        if (!Active) return;
        Active = false;
        _disconnectedAt = _time.GetTimestamp();
    }

    public void Revoke()
    {
        Active = false;
        _revoked = true;
        CryptographicOperations.ZeroMemory(_secret);
    }
}
