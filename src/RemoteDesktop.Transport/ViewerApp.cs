using System.Drawing.Imaging;
using System.Net.Sockets;
using System.Text.Json;
using System.Net.WebSockets;
using RemoteDesktop.Protocol;
using RemoteDesktop.Spike.Input;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Encoders;

namespace RemoteDesktop.Transport;

public sealed class ViewerApp : Form
{
    private readonly string _address;
    private readonly int _port;
    private readonly InternetSignaling? _internet;
    private string? _roomId, _viewerToken;
    private readonly Label _status = new() { Dock = DockStyle.Top, Height = 36 };
    private readonly Button _disconnect = new() { Text = "Disconnect", Dock = DockStyle.Top };
    private readonly RemotePictureBox _picture = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Black };
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _frameLock = new();
    private Bitmap? _pending;
    private readonly System.Windows.Forms.Timer _paintTimer = new() { Interval = 33 };
    private SessionCredentials? _credentials;
    private PeerLink? _link;
    private ISignaling? _signaling;
    private bool _stopping, _finished;
    private long? _lostAt;
    public int ExitCode { get; private set; }

    public ViewerApp(string address, int port, Uri? server = null)
    {
        _address = address; _port = port;
        _internet = server is null ? null : new InternetSignaling(server);
        Text = server is null ? "Remote Desktop Lite - attended LAN viewer" : "Remote Desktop Lite - attended WSS viewer";
        ClientSize = new Size(1000, 650);
        Controls.Add(_picture); Controls.Add(_disconnect); Controls.Add(_status);
        KeyPreview = true;
        _disconnect.Click += (_, _) => Close();
        _paintTimer.Tick += (_, _) =>
        {
            Bitmap? next;
            lock (_frameLock) { next = _pending; _pending = null; }
            if (next is null) return;
            var old = _picture.Image;
            _picture.Image = next;
            old?.Dispose();
        };
        _picture.MouseMove += (_, e) => SendMove(e.Location);
        _picture.MouseDown += (_, e) =>
        {
            _picture.Focus();
            if (SendMove(e.Location) && Button(e.Button) is { } button) Send(new("button", Button: button, Down: true));
        };
        _picture.MouseUp += (_, e) =>
        {
            if (Button(e.Button) is { } button) Send(new("button", Button: button));
        };
        _picture.MouseWheel += (_, e) =>
        {
            if (SendMove(e.Location)) Send(new("wheel", Delta: Math.Clamp(e.Delta, -1200, 1200)));
        };
        KeyDown += (_, e) =>
        {
            if (!_picture.Focused) return;
            Send(new("key", Key: (int)e.KeyCode, Down: true));
            e.SuppressKeyPress = true;
        };
        KeyUp += (_, e) =>
        {
            if (!_picture.Focused) return;
            Send(new("key", Key: (int)e.KeyCode));
            e.SuppressKeyPress = true;
        };
        Deactivate += (_, _) => { if (_link != null) Send(new("release")); };
        _picture.LostFocus += (_, _) => { if (_link != null) Send(new("release")); };
        Shown += async (_, _) =>
        {
            _paintTimer.Start();
            try
            {
                if (_internet != null && !ReadInvitation()) { SetStatus("Connection cancelled."); return; }
                await ConnectLoopAsync();
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception ex) { ExitCode = 1; SetStatus("Viewer stopped: " + ex.Message); }
            finally
            {
                _finished = true;
                _credentials = null;
                if (_stopping) Close();
            }
        };
        FormClosing += (_, e) =>
        {
            if (_finished) return;
            e.Cancel = true;
            _stopping = true;
            _credentials = null;
            try { _signaling?.Send("disconnect", ""); }
            catch (IOException ex) { SetStatus("Disconnect notification failed: " + ex.Message); }
            _lifetime.Cancel();
        };
    }

    private void SetStatus(string text) { _status.Text = text; Console.WriteLine(text); }

    private bool ReadInvitation()
    {
        using var dialog = new Form { Text = "Private session invitation", ClientSize = new Size(650, 130),
            StartPosition = FormStartPosition.CenterParent };
        var input = new TextBox { Left = 12, Top = 40, Width = 620, UseSystemPasswordChar = true };
        var ok = new Button { Text = "Connect", Left = 12, Top = 80, DialogResult = DialogResult.OK };
        dialog.Controls.Add(new Label { Text = "Paste the room-id:secret invitation from the host (valid for 15 minutes).",
            Left = 12, Top = 12, AutoSize = true });
        dialog.Controls.Add(input); dialog.Controls.Add(ok);
        dialog.AcceptButton = ok;
        if (dialog.ShowDialog(this) != DialogResult.OK) return false;
        string[] parts = input.Text.Trim().Split(':');
        if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out _) || !SignalingProtocol.ValidToken(parts[1]))
            throw new ArgumentException("Invalid session invitation.");
        _roomId = parts[0]; _viewerToken = parts[1];
        return true;
    }

    private async Task ConnectLoopAsync()
    {
        while (!_lifetime.IsCancellationRequested)
        {
            try
            {
                SetStatus(_credentials is null ? "Connecting; waiting for host approval." : "Attempting session resume.");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                using ISignaling signaling = _internet is null
                    ? await TcpSignaling.ConnectAsync(_address, _port, timeout.Token)
                    : await _internet.ConnectAsync(_roomId!, "viewer", _viewerToken!, timeout.Token);
                _signaling = signaling;
                signaling.Send("hello", JsonSerializer.Serialize(_credentials ?? new SessionCredentials("", "")));
                var response = await signaling.ReceiveAsync(_lifetime.Token);
                if (response.Kind == "denied")
                {
                    _credentials = null;
                    SetStatus(response.Payload);
                    return;
                }
                if (response.Kind != "grant") throw new InvalidDataException("Expected host grant.");
                var grant = JsonSerializer.Deserialize<SessionGrant>(response.Payload)
                    ?? throw new InvalidDataException("Missing host grant.");
                if (grant.Width <= 0 || grant.Height <= 0) throw new InvalidDataException("Invalid approved monitor.");
                _credentials = grant.Credentials;
                await RunPeerAsync(signaling);
            }
            catch (SessionEndedException ex) { _credentials = null; SetStatus(ex.Message); return; }
            catch (RoomExpiredException ex) { _credentials = null; SetStatus(ex.Message); return; }
            catch (SignalingAuthenticationException)
            {
                _credentials = null; SetStatus("Invitation was rejected by the signaling server."); ExitCode = 1; return;
            }
            catch (Exception ex) when (ex is IOException or SocketException or TimeoutException or OperationCanceledException or WebSocketException)
            {
                if (_lifetime.IsCancellationRequested) return;
                ClearImage();
                SetStatus("Connection lost; input stopped: " + ex.Message);
                if (_credentials is null) { ExitCode = 1; return; }
                _lostAt ??= Environment.TickCount64;
                if (Environment.TickCount64 - _lostAt.Value >= SessionPermission.ResumeWindow.TotalMilliseconds)
                {
                    _credentials = null;
                    SetStatus("Resume window expired. Reopen viewer for new approval.");
                    return;
                }
                await Task.Delay(2000, _lifetime.Token);
            }
            finally { _signaling = null; }
        }
    }

    private async Task RunPeerAsync(ISignaling signaling)
    {
        using var link = new PeerLink(signaling, false);
        using var decoder = new VpxVideoEncoder();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var decodeLock = new object();
        bool decodingStopped = false;
        link.Status += SetStatus;
        link.Peer.OnVideoFrameReceived += (_, _, frame, _) =>
        {
            lock (decodeLock)
            {
                if (decodingStopped) return;
                try
                {
                    foreach (var sample in decoder.DecodeVideo(frame, VideoPixelFormatsEnum.Bgr, VpxCodec.Vp8))
                        QueueFrame(sample.Sample, (int)sample.Width, (int)sample.Height);
                }
                catch (Exception ex)
                {
                    BeginInvoke(() => SetStatus("Decoder failed: " + ex.Message));
                    lifetime.Cancel();
                }
            }
        };
        var pump = link.RunAsync(false, lifetime.Token);
        try
        {
            var ready = Task.WhenAll(link.Ready, link.Authorized).WaitAsync(TimeSpan.FromSeconds(20), _lifetime.Token);
            if (await Task.WhenAny(pump, ready) == pump) await pump;
            await ready;
            _link = link;
            _lostAt = null;
            SetStatus("CONNECTED: click the image to control. Close viewer to revoke the session.");
            await pump;
        }

        finally
        {
            _link = null;
            lifetime.Cancel();
            lock (decodeLock) decodingStopped = true;
            try { await pump; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            ClearImage();
        }
    }

    private sealed class RemotePictureBox : PictureBox
    {
        public RemotePictureBox()
        {
            SetStyle(ControlStyles.Selectable, true);
            TabStop = true;
        }

        protected override bool IsInputKey(Keys keyData) => true;
    }

    private static int? Button(MouseButtons button) => button switch
    {
        MouseButtons.Left => 0, MouseButtons.Right => 1, MouseButtons.Middle => 2, _ => null
    };

    private bool SendMove(Point point)
    {
        if (_picture.Image is not { } image || _link is null) return false;
        var fit = CoordinateMapper.FitRectangle(_picture.ClientSize, image.Size);
        var pixel = CoordinateMapper.ViewerToMonitorPixel(point, fit, new Rectangle(Point.Empty, image.Size));
        if (pixel is not { } p) return false;
        Send(new("move", X: p.X, Y: p.Y, Width: image.Width, Height: image.Height));
        return true;
    }

    private void Send(ControlMessage message)
    {
        if (_link is null) return;
        try { _link.Send(message); }
        catch (IOException ex) { SetStatus("Input stopped: " + ex.Message); }
    }

    private void QueueFrame(byte[] sample, int width, int height)
    {
        if (width <= 0 || height <= 0 || sample.Length < checked(width * height * 3))
            throw new InvalidDataException("Invalid decoded frame.");
        var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        try
        {
            var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            try
            {
                for (int y = 0; y < height; y++)
                    System.Runtime.InteropServices.Marshal.Copy(sample, y * width * 3, data.Scan0 + y * data.Stride, width * 3);
            }
            finally { bitmap.UnlockBits(data); }
            lock (_frameLock) { _pending?.Dispose(); _pending = bitmap; }
        }
        catch { bitmap.Dispose(); throw; }
    }

    private void ClearImage()
    {
        lock (_frameLock) { _pending?.Dispose(); _pending = null; }
        _picture.Image?.Dispose();
        _picture.Image = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _paintTimer.Dispose();
            ClearImage();
            _lifetime.Dispose();
        }
        base.Dispose(disposing);
    }
}
