using System.Text;
using System.Text.Json;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using RemoteDesktop.Protocol;

namespace RemoteDesktop.Transport;

/// <summary>A single negotiated connection; fresh instance for each reconnect.</summary>
public sealed class PeerLink : IDisposable
{
    private readonly ISignaling _signaling;
    private readonly ConnectionAuthentication? _authentication;
    private readonly string _grant;
    private string _offer = "", _answer = "";
    private readonly SynchronizationContext _ui;
    private readonly Queue<RTCIceCandidateInit> _pendingIce = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _authorized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _lastPong = Environment.TickCount64;
    private bool _remoteSet;
    private bool _disposed;
    private RTCDataChannel? _channel;
    private readonly bool _relayOnly;
    private readonly TimeProvider _time;
    private readonly long _iceObtainedAt;
    private readonly TimeSpan? _iceLifetime;

    public RTCPeerConnection Peer { get; }
    public IcePath? SelectedPath { get; private set; }
    public Task Ready => _ready.Task;
    public Task Authorized => _authorized.Task;
    public event Action<ControlMessage>? Input;
    public event Action<string>? Status;
    public event Action<IcePath>? PathChanged;

    public PeerLink(ISignaling signaling, bool host, ConnectionAuthentication? authentication = null, string grant = "",
        IceConfiguration? ice = null, bool relayOnly = false, TimeProvider? time = null)
    {
        _signaling = signaling;
        _authentication = authentication;
        _grant = grant;
        _ui = SynchronizationContext.Current ?? throw new InvalidOperationException("PeerLink needs a UI context.");
        ice ??= new IceConfiguration([]);
        Peer = new RTCPeerConnection(IceTransport.Configure(ice, relayOnly));
        _relayOnly = relayOnly;
        _time = time ?? TimeProvider.System;
        _iceObtainedAt = _time.GetTimestamp();
        if (ice.ExpiresAt is { } expiry)
            _iceLifetime = expiry - _time.GetUtcNow() - TimeSpan.FromSeconds(30);
        Peer.addTrack(new MediaStreamTrack(new VideoFormat(VideoCodecsEnum.VP8, VpxCodec.PayloadId),
            host ? MediaStreamStatusEnum.SendOnly : MediaStreamStatusEnum.RecvOnly));
        Peer.onicecandidate += candidate =>
        {
            if (candidate != null) Post(() => _signaling.Send("ice", candidate.toJSON()));
        };
        Peer.onconnectionstatechange += state => Post(() =>
        {
            Status?.Invoke($"WebRTC: {state}");
            if (state == RTCPeerConnectionState.connected) UpdatePath();
            if (state is RTCPeerConnectionState.failed or RTCPeerConnectionState.closed or RTCPeerConnectionState.disconnected)
                Fail(new IOException($"WebRTC connection {state}."));
        });
        Peer.onicecandidateerror += (_, _) => Post(() =>
            Status?.Invoke("ICE candidate gathering failed; check server reachability, credentials and supported transport."));
        Peer.ondatachannel += channel => Post(() => Attach(channel));
    }

    private void Post(Action action) => _ui.Post(_ =>
    {
        if (_disposed) return;
        try { action(); }
        catch (Exception ex) { Fail(ex); }
    }, null);

    private void Fail(Exception ex) => _failure.TrySetException(ex);

    private void Attach(RTCDataChannel channel)
    {
        if (_channel != null || channel.label != "control") throw new InvalidDataException("Unexpected DataChannel.");
        _channel = channel;
        channel.onopen += () => Post(MarkReady);
        channel.onclose += () => Post(() => Fail(new IOException("Control channel closed.")));
        channel.onmessage += (_, _, data) => Post(() =>
        {
            if (data.Length > 2048) throw new InvalidDataException("Remote input message is too large.");
            var message = JsonSerializer.Deserialize<ControlMessage>(data)
                ?? throw new InvalidDataException("Missing remote input.");
            if (!message.IsValid) throw new InvalidDataException("Invalid remote input.");
            Input?.Invoke(message);
        });
        if (channel.readyState == RTCDataChannelState.open) MarkReady();
    }

    private void MarkReady()
    {
        UpdatePath();
        if (_relayOnly && SelectedPath?.LocalType != RTCIceCandidateType.relay)
            throw new InvalidDataException("Relay-only policy was not satisfied; refusing this connection.");
        _ready.TrySetResult();
    }

    private void UpdatePath()
    {
        var pair = Peer.GetRtpChannel().NominatedEntry;
        if (pair is null) return;
        var path = new IcePath(pair.LocalCandidate.type, pair.RemoteCandidate.type, pair.LocalCandidate.protocol,
            pair.LocalCandidate.type == RTCIceCandidateType.relay ? pair.LocalCandidate.IceServer?.Protocol : null);
        if (path == SelectedPath) return;
        SelectedPath = path;
        PathChanged?.Invoke(path);
    }

    public void Send(ControlMessage message)
    {
        if (!message.IsValid) throw new InvalidDataException("Invalid local input.");
        if (_channel?.readyState != RTCDataChannelState.open) throw new IOException("Input channel is not open.");
        _channel.send(JsonSerializer.Serialize(message));
    }

    public async Task RunAsync(bool host, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (host)
        {
            Attach(await Peer.createDataChannel("control", new RTCDataChannelInit { ordered = true }));
            var offer = Peer.createOffer();
            await Peer.setLocalDescription(offer);
            _offer = offer.toJSON();
            SendDescription("offer", _offer);
        }
        var reader = ReadAsync(host, lifetime.Token);
        var watchdog = WatchAsync(lifetime.Token);
        try
        {
            var ended = await Task.WhenAny(reader, watchdog, _failure.Task);
            await ended;
        }
        finally
        {
            lifetime.Cancel();
            try { await Task.WhenAll(reader, watchdog); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }
    }

    private async Task ReadAsync(bool host, CancellationToken ct)
    {
        while (true)
        {
            var message = await _signaling.ReceiveAsync(ct);
            switch (message.Kind)
            {
                case "offer" when !host && !_remoteSet:
                case "answer" when host && !_remoteSet:
                case "signed-offer" when !host && !_remoteSet:
                case "signed-answer" when host && !_remoteSet:
                    string payload = message.Payload;
                    if (_authentication != null)
                    {
                        var signed = DeviceAuthentication.Read<SignedDescription>(message, host ? "signed-answer" : "signed-offer");
                        payload = _authentication.VerifyDescription(signed, host ? _offer : "", _grant);
                        RequireFingerprint(payload);
                    }
                    else if (message.Kind.StartsWith("signed-", StringComparison.Ordinal))
                        throw new DeviceAuthenticationException("Signed session cannot fall back to unauthenticated WebRTC.");
                    if (!RTCSessionDescriptionInit.TryParse(payload, out var description) ||
                        description.type != (host ? RTCSdpType.answer : RTCSdpType.offer) ||
                        Peer.setRemoteDescription(description) != SetDescriptionResultEnum.OK)
                        throw new InvalidDataException("WebRTC description was rejected.");
                    _remoteSet = true;
                    if (host) _answer = payload; else _offer = payload;
                    while (_pendingIce.TryDequeue(out var queued)) Peer.addIceCandidate(queued);
                    if (!host)
                    {
                        var answer = Peer.createAnswer();
                        await Peer.setLocalDescription(answer);
                        _answer = answer.toJSON();
                        SendDescription("answer", _answer);
                    }
                    break;
                case "ice":
                    if (!RTCIceCandidateInit.TryParse(message.Payload, out var ice))
                        throw new InvalidDataException("Invalid ICE candidate.");
                    if (_remoteSet) Peer.addIceCandidate(ice);
                    else if (_pendingIce.Count < 64) _pendingIce.Enqueue(ice);
                    else throw new InvalidDataException("Too many pending ICE candidates.");
                    break;
                case "ping": _signaling.Send("pong", ""); break;
                case "pong": _lastPong = Environment.TickCount64; break;
                case "active" when !host && _remoteSet && !_authorized.Task.IsCompleted:
                    if (_authentication != null)
                        _authentication.VerifyActivation(message.Payload, _offer, _answer, _grant);
                    _authorized.TrySetResult();
                    break;
                case "disconnect": throw new SessionEndedException("Peer explicitly disconnected.");
                default: throw new InvalidDataException("Unexpected signaling message.");
            }
        }
    }

    private async Task WatchAsync(CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(1000, ct);
            if (_iceLifetime is { } lifetime && _time.GetElapsedTime(_iceObtainedAt) >= lifetime)
                throw new IOException("TURN credentials nearing expiry; reconnecting with fresh credentials.");
            UpdatePath();
            if (Environment.TickCount64 - _lastPong > 6000) throw new TimeoutException("Signaling heartbeat lost.");
            _signaling.Send("ping", "");
        }
    }

    public void Disconnect() => _signaling.Send("disconnect", "");
    public void ConfirmActivation() => _signaling.Send("active",
        _authentication?.SignActivation(_offer, _answer, _grant) ?? "");

    private void SendDescription(string kind, string description)
    {
        if (_authentication == null) _signaling.Send(kind, description);
        else
        {
            RequireFingerprint(description);
            DeviceAuthentication.Send(_signaling, "signed-" + kind,
                _authentication.SignDescription(description, kind == "answer" ? _offer : "", _grant));
        }
    }

    private static void RequireFingerprint(string payload)
    {
        if (!RTCSessionDescriptionInit.TryParse(payload, out var description) ||
            !description.sdp.Split('\n').Any(line => line.TrimEnd('\r').StartsWith("a=fingerprint:sha-256 ", StringComparison.OrdinalIgnoreCase)))
            throw new DeviceAuthenticationException("Signed WebRTC description must include a SHA-256 DTLS fingerprint.");
    }

    public void Dispose()
    {
        _disposed = true;
        Peer.Close("session ended");
        Peer.Dispose();
    }
}

public sealed class SessionEndedException(string message) : IOException(message);
