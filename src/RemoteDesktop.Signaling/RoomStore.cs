using System.Collections.Concurrent;
using RemoteDesktop.Protocol;

namespace RemoteDesktop.Signaling;

public sealed class RoomStore(TimeProvider time) : BackgroundService
{
    private readonly ConcurrentDictionary<string, SignalingRoom> _rooms = new();
    private readonly object _creationLock = new();

    public RoomTicket? Create()
    {
        lock (_creationLock)
        {
            if (_rooms.Count >= 100) return null;
            var ticket = new RoomTicket(Guid.NewGuid().ToString("N"), SignalingProtocol.NewToken(),
                SignalingProtocol.NewToken(), time.GetUtcNow() + SignalingProtocol.InvitationLifetime);
            _rooms[ticket.RoomId] = new SignalingRoom(ticket, time);
            return ticket;
        }
    }

    public SignalingRoom? Find(string id)
    {
        if (!_rooms.TryGetValue(id, out var room)) return null;
        if (!room.Expired) return room;
        Remove(id, room);
        return null;
    }

    public void Revoke(string id)
    {
        if (_rooms.TryGetValue(id, out var room)) Remove(id, room);
    }

    private void Remove(string id, SignalingRoom room)
    {
        _rooms.TryRemove(new KeyValuePair<string, SignalingRoom>(id, room));
        room.Revoke();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), time);
            while (await timer.WaitForNextTickAsync(stoppingToken))
                foreach (var (id, room) in _rooms)
                    if (room.Expired) Remove(id, room);
        }
        finally
        {
            foreach (var (id, room) in _rooms) Remove(id, room);
        }
    }
}

public sealed class SignalingRoom
{
    private readonly object _lock = new();
    private readonly TimeProvider _time;
    private readonly byte[] _hostHash, _viewerHash;
    private readonly long _createdAt;
    private long? _lostAt;
    private bool _authorized, _active, _revoked;
    private Pair _pair = new();

    public SignalingRoom(RoomTicket ticket, TimeProvider time)
    {
        _time = time;
        _createdAt = time.GetTimestamp();
        _hostHash = SignalingProtocol.TokenHash(ticket.HostToken);
        _viewerHash = SignalingProtocol.TokenHash(ticket.ViewerToken);
    }

    public bool Expired
    {
        get
        {
            lock (_lock) return _revoked ||
                (!_authorized && _time.GetElapsedTime(_createdAt) >= SignalingProtocol.InvitationLifetime) ||
                (_authorized && !_active && _lostAt is { } lost && _time.GetElapsedTime(lost) >= SignalingProtocol.ResumeLifetime);
        }
    }

    public bool Authenticate(string role, string? token) => role switch
    {
        "host" => SignalingProtocol.Matches(token, _hostHash),
        "viewer" => SignalingProtocol.Matches(token, _viewerHash),
        _ => false
    };

    public bool TryReserve(string role, out Pair pair)
    {
        lock (_lock)
        {
            pair = _pair;
            if (Expired || role is not ("host" or "viewer")) return false;
            if (role == "host")
            {
                if (pair.HostReserved) return false;
                pair.HostReserved = true;
            }
            else
            {
                if (pair.ViewerReserved) return false;
                pair.ViewerReserved = true;
            }
            return true;
        }
    }

    public void Attach(Pair pair, string role, WebSocketSignaling signal)
    {
        lock (_lock)
        {
            if (_pair != pair || Expired) throw new IOException("Room connection is no longer current.");
            if (role == "host") pair.Host = signal; else pair.Viewer = signal;
            if (pair.Host != null && pair.Viewer != null) pair.Ready.TrySetResult();
        }
    }

    public void Activate(Pair pair)
    {
        lock (_lock)
        {
            if (pair != _pair || Expired) throw new InvalidDataException("Room activation expired.");
            _active = _authorized = true;
            _lostAt = null;
        }
    }

    public void Detach(Pair pair)
    {
        lock (_lock)
        {
            if (pair == _pair)
            {
                if (_active) _lostAt = _time.GetTimestamp();
                _active = false;
                _pair = new Pair();
                pair.Cancel();
            }
            pair.Release();
        }
    }

    public void Revoke()
    {
        lock (_lock)
        {
            _revoked = true;
            _active = false;
            _pair.Cancel();
        }
    }

    public sealed class Pair
    {
        private int _cancelled, _released;
        public bool HostReserved, ViewerReserved;
        public WebSocketSignaling? Host, Viewer;
        public CancellationTokenSource Lifetime { get; } = new();
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Cancel()
        {
            if (Interlocked.Exchange(ref _cancelled, 1) != 0) return;
            Lifetime.Cancel();
            Host?.Dispose();
            Viewer?.Dispose();
            if (!HostReserved && !ViewerReserved) Lifetime.Dispose();
        }

        public void Release()
        {
            if (++_released == (HostReserved ? 1 : 0) + (ViewerReserved ? 1 : 0)) Lifetime.Dispose();
        }
    }
}
