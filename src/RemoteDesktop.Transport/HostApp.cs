using System.Drawing.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Net.WebSockets;
using RemoteDesktop.Protocol;
using Microsoft.Win32;
using RemoteDesktop.Spike.Capture;
using RemoteDesktop.Spike.Input;
using RemoteDesktop.Spike.UI;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Encoders;

namespace RemoteDesktop.Transport;

public sealed class HostApp : Form
{
    private readonly IPAddress _bind;
    private readonly int _port, _fps;
    private readonly InternetSignaling? _internet;
    private readonly string? _identityDirectory;
    private readonly bool _relayOnly;
    private readonly Label _iceStatus = new() { AutoSize = true, MaximumSize = new Size(650, 0) };
    private RoomTicket? _room;
    private readonly TextBox _invitation = new() { ReadOnly = true, Width = 650, Visible = false };
    private readonly ComboBox _monitors = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 500 };
    private readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(650, 0) };
    private readonly Button _disconnect = new() { Text = "Disconnect session", AutoSize = true };
    private readonly Button _trusted = new() { Text = "Trusted devices", AutoSize = true, Enabled = false };
    private readonly TextBox _identityDisplay = new() { ReadOnly = true, Width = 650, Visible = false };
    private DeviceIdentity? _identity;
    private bool _sessionAvailable = true;
    private readonly InputGate _gate = new();
    private readonly InputInjector _injector;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _connection;
    private SessionPermission? _permission;
    private PeerLink? _link;
    private TcpListener? _listener;
    private bool _stopping, _finished;
    private readonly System.Windows.Forms.Timer _expiryTimer = new() { Interval = 1000 };
    public int ExitCode { get; private set; }

    public HostApp(IPAddress bind, int port, int fps, int seconds, Uri? server = null, string? identityDirectory = null,
        bool relayOnly = false)
    {
        _bind = bind; _port = port; _fps = fps;
        _internet = server is null ? null : new InternetSignaling(server);
        _identityDirectory = identityDirectory;
        _relayOnly = relayOnly;
        _injector = new InputInjector(new SendInputSink(), _gate, () => SystemInformation.VirtualScreen);
        Text = server is null ? "Remote Desktop Lite - attended LAN host" : "Remote Desktop Lite - WSS host";
        ClientSize = new Size(700, 340);
        var layout = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, Padding = new Padding(12) };
        layout.Controls.Add(new Label { Text = server is null ? "Isolated LAN only: signaling is NOT encrypted." :
            "HTTPS/WSS: consent required unless automatic access is explicitly enabled for a paired device.", AutoSize = true });
        layout.Controls.Add(_monitors); layout.Controls.Add(_disconnect); layout.Controls.Add(_status);
        layout.Controls.Add(_iceStatus);
        layout.Controls.Add(_invitation);
        if (_internet != null || identityDirectory != null) { layout.Controls.Add(_identityDisplay); layout.Controls.Add(_trusted); }
        Controls.Add(layout);
        foreach (var monitor in MonitorInfo.List()) _monitors.Items.Add(monitor);
        _monitors.SelectedIndex = 0;
        _disconnect.Click += (_, _) => Revoke("Host revoked permission.");
        _trusted.Click += (_, _) =>
        {
            if (_identity is null) return;
            TrustDialogs.Manage(this, _identity, _monitors.SelectedItem as MonitorInfo, key =>
            {
                if (_permission?.DeviceId == DeviceAuthentication.Fingerprint(key)) Revoke("Trusted-device access stopped.");
            }, error => { Revoke("Trust policy failed: " + error); _lifetime.Cancel(); });
        };
        _expiryTimer.Tick += (_, _) =>
        {
            if (_permission?.Expired == true) Revoke("Resume permission expired; new approval required.");
        };
        Shown += async (_, _) =>
        {
            if (seconds > 0) _lifetime.CancelAfter(TimeSpan.FromSeconds(seconds));
            SystemEvents.SessionSwitch += SessionSwitch;
            _expiryTimer.Start();
            try
            {
                if (_internet != null || _identityDirectory != null)
                {
                    _identity = TrustDialogs.Open(this, _identityDirectory);
                    _identityDisplay.Visible = true;
                    _identityDisplay.Text = "My fingerprint: " + _identity.Id;
                    _trusted.Enabled = true;
                }
                await ListenAsync();
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception ex) { ExitCode = 1; SetStatus("Host stopped: " + ex.Message); }
            finally
            {
                Revoke("Host stopped.");
                SystemEvents.SessionSwitch -= SessionSwitch;
                _listener?.Stop();
                _trusted.Enabled = false;
                _finished = true;
                if (_stopping || seconds > 0) Close();
            }
        };
        FormClosing += (_, e) =>
        {
            if (_finished) return;
            e.Cancel = true;
            _stopping = true;
            Revoke("Host closing.");
            _lifetime.Cancel();
        };
    }

    private void SetStatus(string text) { _status.Text = text; Console.WriteLine(text); }

    private void SessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff or
            SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
            BeginInvoke(() => { _sessionAvailable = false; Revoke("Windows session unavailable: " + e.Reason); });
        else if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect)
            BeginInvoke(() => _sessionAvailable = InteractiveDesktop.Available);
    }

    private void CloseGate()
    {
        _gate.Close();
        _injector.ReleaseAll();
        if (_injector.HeldCount != 0)
            SetStatus($"Failed to release {_injector.HeldCount} inputs; Win32 error {_injector.LastWin32Error}.");
    }

    private void Revoke(string reason)
    {
        CloseGate();
        _permission?.Revoke();
        _permission = null;
        try { _link?.Disconnect(); }
        catch (IOException ex) { SetStatus("Disconnect notification failed: " + ex.Message); }
        _room = null;
        _invitation.Clear();
        _connection?.Cancel();
        _monitors.Enabled = true;
        SetStatus(reason);
    }

    private async Task ListenAsync()
    {
        if (_internet is null)
        {
            _listener = new TcpListener(_bind, _port);
            _listener.Start();
            SetStatus($"Listening on {_bind}:{_port}; approval required.");
        }
        while (!_lifetime.IsCancellationRequested)
        {
            var accepted = await AcceptSignalingAsync();
            using var signaling = accepted.Signal;
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _connection = connection;
            SessionPermission? admittedPermission = null;
            try
            {
                using var helloTimeout = CancellationTokenSource.CreateLinkedTokenSource(connection.Token);
                if (_internet is null) helloTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                var hello = await signaling.ReceiveAsync(helloTimeout.Token);
                ConnectionAuthentication? authentication = null;
                SessionCredentials credentials;
                if (_identity != null)
                {
                    _identity.EnsureCurrent();
                    var request = await DeviceSession.AcceptAsync(signaling, hello, _identity,
                        (key, name) => TrustDialogs.ConfirmPair(this, _identity, key, name), connection.Token);
                    authentication = request.Authentication;
                    credentials = request.Credentials;
                }
                else
                {
                    if (hello.Kind != "hello") throw new InvalidDataException("Expected a session request.");
                    credentials = JsonSerializer.Deserialize<SessionCredentials>(hello.Payload)
                        ?? throw new InvalidDataException("Missing session credentials.");
                }
                if (!_sessionAvailable || !InteractiveDesktop.Available)
                {
                    signaling.Send("denied", "Interactive Windows session is unavailable.");
                    continue;
                }
                SessionPermission permission;
                if (!string.IsNullOrEmpty(credentials.SessionId))
                {
                    if (_permission is null || !_permission.CanResume(credentials, authentication?.PeerId))
                    {
                        signaling.Send("denied", "Resume denied or expired. New host approval is required.");
                        continue;
                    }
                    permission = _permission;
                }
                else
                {
                    string peerDescription = authentication == null ? accepted.Description :
                        authentication.PeerName + " [" + authentication.PeerId + "]";
                    if (_monitors.SelectedItem is not MonitorInfo monitor || monitor.CurrentBounds is not { } bounds)
                        throw new InvalidOperationException("Selected monitor is unavailable.");
                    bool automatic = authentication?.RequestsAutomatic == true &&
                        _identity?.Find(authentication.PeerKey) is { Confirmed: true, Automatic: { } automaticGrant } &&
                        automaticGrant.Bounds == bounds && automaticGrant.MonitorDeviceName == monitor.DeviceName;
                    SetStatus((automatic ? "Automatic access: " : "Viewer requests access: ") + peerDescription);
                    if (!automatic && MessageBox.Show(this, $"Allow this client to VIEW and CONTROL the selected monitor?\n\n{peerDescription}\n\n{(_internet is null ? "LAN identity is not verified." : "Device signatures verified; pairing alone does not waive consent.")}",
                        "Remote access request", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    {
                        signaling.Send("denied", "Host declined access.");
                        continue;
                    }
                    if (connection.IsCancellationRequested) continue;
                    CloseGate();
                    if (_injector.HeldCount != 0) throw new InvalidOperationException("Cannot grant access while input release has failed.");
                    _permission?.Revoke();
                    permission = _permission = new SessionPermission(bounds, deviceId: authentication?.PeerId);
                    credentials = permission.Grant.Credentials;
                }
                admittedPermission = permission;
                _monitors.Enabled = false;
                signaling.Send("grant", JsonSerializer.Serialize(permission.Grant));
                await ServeAsync(signaling, permission, credentials, authentication, connection.Token);
            }
            catch (SessionEndedException ex) { Revoke(ex.Message); }
            catch (DeviceAuthenticationException ex)
            {
                try { signaling.Send("denied", "Device authentication or pairing failed."); }
                catch (IOException notification) { SetStatus("Rejection notification failed: " + notification.Message); }
                if (admittedPermission != null) Revoke("Device authentication failed: " + ex.Message);
                else SetStatus("Device request rejected: " + ex.Message);
            }
            catch (InvalidDataException ex)
            {
                if (admittedPermission != null) Revoke("Protocol rejected: " + ex.Message);
                else SetStatus("Request rejected: " + ex.Message);
            }
            catch (JsonException ex)
            {
                if (admittedPermission != null) Revoke("Invalid protocol JSON: " + ex.Message);
                else SetStatus("Invalid request JSON: " + ex.Message);
            }
            catch (OperationCanceledException)
            {
                SetStatus("Connection cancelled or request timed out.");
            }
            catch (Exception ex) when (ex is IOException or SocketException or TimeoutException)
            {
                SetStatus("Connection interrupted: " + ex.Message);
            }
            catch (Exception ex)
            {
                Revoke("Session failed: " + ex.Message);
                ExitCode = 1;
            }
            finally
            {
                CloseGate();
                _permission?.Suspend();
                if (_permission != null) SetStatus("Input stopped. Resume available for up to 5 minutes.");
                _link = null;
                _iceStatus.Text = "ICE: no active connection.";
                _connection = null;
            }
        }
    }

    private async Task<(ISignaling Signal, string Description)> AcceptSignalingAsync()
    {
        if (_internet is null)
        {
            var socket = await _listener!.AcceptTcpClientAsync(_lifetime.Token);
            return (new TcpSignaling(socket), socket.Client.RemoteEndPoint?.ToString() ?? "LAN client");
        }
        while (true)
        {
            _lifetime.Token.ThrowIfCancellationRequested();
            try
            {
                if (_room is null)
                {
                    _room = await _internet.CreateAsync(_lifetime.Token, _identity == null ? null :
                        new DeviceRegistration(_identity.PublicKey, _identity.Peers.Where(peer => peer.Confirmed).Select(peer => peer.PublicKey).ToArray()));
                    _invitation.Visible = true;
                    _invitation.Text = _room.RoomId + ":" + _room.ViewerToken;
                    SetStatus($"Invitation ready until {_room.InvitationExpiresAt.LocalDateTime:t}; share privately.");
                }
                return (await _internet.ConnectAsync(_room.RoomId, "host", _room.HostToken, _lifetime.Token),
                    "WSS viewer with session invitation");
            }
            catch (RoomExpiredException ex) { Revoke(ex.Message); }
            catch (SignalingAuthenticationException ex)
            {
                throw new InvalidOperationException("Signaling server rejected host credentials.", ex);
            }
            catch (Exception ex) when (ex is HttpRequestException or WebSocketException or IOException)
            {
                SetStatus("Signaling unavailable; retrying: " + ex.Message);
            }
            await Task.Delay(2000, _lifetime.Token);
        }
    }

    private async Task ServeAsync(ISignaling signaling, SessionPermission permission, SessionCredentials credentials,
        ConnectionAuthentication? authentication, CancellationToken ct)
    {
        var ice = _internet is null ? new IceConfiguration([]) :
            await _internet.GetIceAsync(_room!.RoomId, "host", _room.HostToken, ct);
        _iceStatus.Text = ice.Servers.Length == 0 ? "ICE: host candidates only; no STUN/TURN configured." :
            "ICE: gathering candidates; policy=" + (_relayOnly ? "relay only" : "direct or relay") + ".";
        using var link = new PeerLink(signaling, true, authentication, JsonSerializer.Serialize(permission.Grant), ice, _relayOnly);
        link.PathChanged += path => { _iceStatus.Text = path.ToString(); Console.WriteLine(_iceStatus.Text); };
        _link = link;
        string peerText = authentication == null ? "LAN client" : authentication.PeerName + " [" + authentication.PeerId[..12] + "]";
        link.Status += status => SetStatus(permission.Active ? "ACTIVE: " + peerText + "; " + status : status);
        link.Input += message =>
        {
            if (!permission.Active || !_gate.IsOpen) return;
            if (!_sessionAvailable || !InteractiveDesktop.Available) throw new SessionEndedException("Interactive desktop unavailable.");
            var result = message.Apply(_injector, permission.MonitorBounds);
            if (result != InjectResult.Sent) throw new InvalidOperationException($"Remote input {result}; Win32 error {_injector.LastWin32Error}.");
        };
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pump = link.RunAsync(true, lifetime.Token);
        Task captureTask = Task.CompletedTask;
        try
        {
            var ready = link.Ready.WaitAsync(TimeSpan.FromSeconds(20), ct);
            if (await Task.WhenAny(pump, ready) == pump) await pump;
            await ready;
            _identity?.EnsureCurrent();
            if (!_sessionAvailable || !InteractiveDesktop.Available)
                throw new SessionEndedException("Interactive desktop unavailable during setup.");
            if (!ReferenceEquals(_permission, permission) || !permission.Activate(credentials))
                throw new SessionEndedException("Permission expired or was revoked during connection setup.");
            if (_injector.HeldCount != 0) throw new InvalidOperationException("Input release failed; cannot resume.");
            _gate.Open();
            link.ConfirmActivation();
            SetStatus("ACTIVE: " + peerText + " is viewing and controlling the selected monitor.");
            captureTask = CaptureAsync(link, permission, lifetime.Token);
            await await Task.WhenAny(pump, captureTask);
        }
        finally
        {
            CloseGate();
            lifetime.Cancel();
            try { await Task.WhenAll(pump, captureTask); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }

    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _expiryTimer.Dispose();
            _lifetime.Dispose();
            _identity?.Dispose();
        }
        base.Dispose(disposing);
    }

    private async Task CaptureAsync(PeerLink link, SessionPermission permission, CancellationToken ct)
    {
        using var capture = new MonitorCapture();
        using var encoder = new VpxVideoEncoder();
        if (_monitors.SelectedItem is not MonitorInfo monitor || monitor.CurrentBounds != permission.MonitorBounds)
            throw new InvalidOperationException("Approved monitor changed.");
        string? captureError = null;
        capture.Faulted += error => Volatile.Write(ref captureError, error);
        capture.Start(monitor.Handle);
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1.0 / _fps), ct);
                _identity?.EnsureCurrent();
                if (!_sessionAvailable || !InteractiveDesktop.Available)
                    throw new SessionEndedException("Interactive desktop unavailable during capture.");
                if (Volatile.Read(ref captureError) is { } error) throw new InvalidOperationException("Capture: " + error);
                if (monitor.CurrentBounds != permission.MonitorBounds)
                    throw new InvalidOperationException("Monitor configuration changed; new approval required.");
                using var frame = capture.Mailbox.Take();
                if (frame is null) continue;
                var data = frame.Bitmap.LockBits(new Rectangle(0, 0, frame.Width, frame.Height),
                    ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                byte[] pixels;
                try
                {
                    pixels = new byte[frame.Width * frame.Height * 4];
                    for (int y = 0; y < frame.Height; y++)
                        System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * frame.Width * 4, frame.Width * 4);
                }
                finally { frame.Bitmap.UnlockBits(data); }
                var encoded = encoder.EncodeVideo(frame.Width, frame.Height, pixels, VideoPixelFormatsEnum.Bgra, VpxCodec.Vp8);
                if (encoded is { Length: > 0 } && permission.Active)
                    link.Peer.SendVideo((uint)(VpxCodec.ClockRate / _fps), encoded);
            }
        }
        finally { capture.Stop(); }
    }
}
