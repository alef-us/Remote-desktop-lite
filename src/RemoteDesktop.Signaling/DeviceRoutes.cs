using RemoteDesktop.Protocol;

namespace RemoteDesktop.Signaling;

public sealed class DeviceRoutes(RoomStore rooms, TimeProvider time)
{
    private sealed record Route(RoomTicket Ticket, HashSet<string> Viewers);
    private sealed record Challenge(string HostId, string ViewerKey, long Created);
    private readonly object _lock = new();
    private readonly Dictionary<string, Route> _routes = new();
    private readonly Dictionary<string, Challenge> _challenges = new();
    public static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(2);

    public RoomTicket? Register(DeviceRegistration registration)
    {
        string hostId = DeviceAuthentication.Fingerprint(registration.PublicKey);
        if (registration.ViewerKeys is null || registration.ViewerKeys.Length > 100)
            throw new DeviceAuthenticationException("Invalid registered viewer list.");
        foreach (string key in registration.ViewerKeys) DeviceAuthentication.Fingerprint(key);
        lock (_lock)
        {
            foreach (string stale in _routes.Where(entry => rooms.Find(entry.Value.Ticket.RoomId) == null).Select(entry => entry.Key).ToArray())
                _routes.Remove(stale);
            if (!_routes.ContainsKey(hostId) && _routes.Count >= 100) return null;
            if (_routes.TryGetValue(hostId, out var previous)) rooms.Revoke(previous.Ticket.RoomId);
            var ticket = rooms.Create();
            if (ticket == null) return null;
            _routes[hostId] = new(ticket, registration.ViewerKeys.ToHashSet(StringComparer.Ordinal));
            return ticket;
        }
    }

    public RoutingChallenge? ChallengeFor(string hostId, string viewerKey)
    {
        DeviceAuthentication.Fingerprint(viewerKey);
        lock (_lock)
        {
            foreach (string stale in _challenges.Where(entry => time.GetElapsedTime(entry.Value.Created) >= ChallengeLifetime)
                .Select(entry => entry.Key).ToArray()) _challenges.Remove(stale);
            if (!_routes.TryGetValue(hostId, out var route) || !route.Viewers.Contains(viewerKey) ||
                rooms.Find(route.Ticket.RoomId) == null || _challenges.Count >= 100) return null;
            string nonce = SignalingProtocol.NewToken();
            _challenges[nonce] = new(hostId, viewerKey, time.GetTimestamp());
            return new(nonce);
        }
    }

    public ViewerRoute? Resolve(string hostId, RoutingProof proof)
    {
        if (!SignalingProtocol.ValidToken(proof.Nonce)) return null;
        lock (_lock)
        {
            if (!_challenges.Remove(proof.Nonce, out var challenge) || challenge.HostId != hostId ||
                challenge.ViewerKey != proof.PublicKey || time.GetElapsedTime(challenge.Created) >= ChallengeLifetime ||
                !_routes.TryGetValue(hostId, out var route) || !route.Viewers.Contains(proof.PublicKey) ||
                rooms.Find(route.Ticket.RoomId) == null) return null;
            DeviceAuthentication.Verify(proof.PublicKey,
                DeviceAuthentication.RoutingTranscript(hostId, proof.PublicKey, proof.Nonce), proof.Signature);
            return new(route.Ticket.RoomId, route.Ticket.ViewerToken);
        }
    }
}
