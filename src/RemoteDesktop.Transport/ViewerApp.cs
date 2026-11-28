using System.Drawing;
using System.Drawing.Imaging;
using System.Diagnostics;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Encoders;

namespace RemoteDesktop.Transport;

public static class ViewerApp
{
    public static int Run(string address, int port, CancellationToken ct)
    {
        using var form = new ViewerForm();
        form.Shown += async (_, _) =>
        {
            try { await ConnectAsync(form, address, port, ct); }
            catch (Exception ex) { Console.WriteLine("Viewer: " + ex.Message); form.Close(); }
        };
        Application.Run(form);
        return 0;
    }

    private static async Task ConnectAsync(ViewerForm form, string address, int port, CancellationToken ct)
    {
        using var signaling = await Signaling.ConnectAsync(address, port, ct);
        using var decoder = new VpxVideoEncoder();
        var pc = new RTCPeerConnection(null);
        var track = new MediaStreamTrack(new VideoFormat(VideoCodecsEnum.VP8, VpxCodec.PayloadId), MediaStreamStatusEnum.RecvOnly);
        pc.addTrack(track);
        long received = 0;
        pc.OnVideoFrameReceived += (_, _, frame, fmt) =>
        {
            if (Interlocked.Increment(ref received) == 1) Console.WriteLine($"Viewer: first frame {frame.Length} bytes, format {fmt.Codec}");
            try
            {
                foreach (var s in decoder.DecodeVideo(frame, VideoPixelFormatsEnum.Bgr, VpxCodec.Vp8))
                    form.Present(s.Sample, (int)s.Width, (int)s.Height, (int)s.Width * 3);
            }
            catch (Exception ex) { Console.WriteLine("Viewer: decode error " + ex.Message); }
        };
        pc.onconnectionstatechange += state =>
        {
            Console.WriteLine($"Viewer: connection state {state}");
            if (state is RTCPeerConnectionState.closed or RTCPeerConnectionState.failed or RTCPeerConnectionState.disconnected)
                form.BeginInvoke(form.Close);
        };
        pc.onicecandidate += c => { if (c != null) signaling.Send("ice", c.toJSON()); };

        while (await signaling.ReceiveAsync(ct) is { } msg)
        {
            if (msg.Kind == "offer" && RTCSessionDescriptionInit.TryParse(msg.Payload, out var offer))
            {
                var setResult = pc.setRemoteDescription(offer);
                Console.WriteLine($"Viewer: offer applied: {setResult}");
                var answer = pc.createAnswer();
                await pc.setLocalDescription(answer);
                signaling.Send("answer", answer.toJSON());
            }
            else if (msg.Kind == "ice" && RTCIceCandidateInit.TryParse(msg.Payload, out var ice))
            {
                pc.addIceCandidate(ice);
            }
        }
    }
}

public sealed class ViewerForm : Form
{
    private Bitmap? _image;
    private readonly object _lock = new();
    private long _frames, _windowFrames;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TimeSpan _windowStart;

    public ViewerForm()
    {
        Text = "Remote Desktop Lite — transport spike viewer";
        ClientSize = new Size(960, 540);
        DoubleBuffered = true;
    }

    /// <summary>Called from the decoder thread; sample is 24-bit BGR.</summary>
    public void Present(byte[] sample, int width, int height, int stride)
    {
        var bmp = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        var data = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        for (int y = 0; y < height; y++)
            System.Runtime.InteropServices.Marshal.Copy(sample, y * stride, data.Scan0 + y * data.Stride, Math.Min(stride, data.Stride));
        bmp.UnlockBits(data);

        Bitmap? old;
        lock (_lock) { old = _image; _image = bmp; }
        old?.Dispose();
        _frames++; _windowFrames++;

        if (_clock.Elapsed - _windowStart >= TimeSpan.FromSeconds(5))
        {
            Console.WriteLine($"Viewer: {_windowFrames / (_clock.Elapsed - _windowStart).TotalSeconds:F1} fps decoded, {width}x{height}");
            _windowFrames = 0; _windowStart = _clock.Elapsed;
        }
        if (IsHandleCreated) BeginInvoke(Invalidate);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        lock (_lock)
        {
            if (_image != null) e.Graphics.DrawImage(_image, ClientRectangle);
        }
    }
}
