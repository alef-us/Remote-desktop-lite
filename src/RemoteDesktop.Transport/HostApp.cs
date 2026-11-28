using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using RemoteDesktop.Spike.Capture;
using RemoteDesktop.Spike.UI;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Encoders;

namespace RemoteDesktop.Transport;

/// <summary>Captures the primary monitor (Phase 1 capture), encodes VP8 and sends it over WebRTC.</summary>
public sealed class HostApp(int port, int fps, int seconds)
{
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var monitor = MonitorInfo.List().First(m => m.Primary);
        Console.WriteLine($"Host: monitor {monitor}; waiting for viewer on 127.0.0.1:{port}");
        using var signaling = await Signaling.AcceptAsync(port, ct);
        Console.WriteLine("Host: viewer connected to signaling");

        using var encoder = new VpxVideoEncoder();
        var pc = new RTCPeerConnection(null);
        var track = new MediaStreamTrack(new VideoFormat(VideoCodecsEnum.VP8, VpxCodec.PayloadId), MediaStreamStatusEnum.SendOnly);
        pc.addTrack(track);

        var connected = new TaskCompletionSource();
        pc.onconnectionstatechange += state =>
        {
            Console.WriteLine($"Host: connection state {state}");
            if (state == RTCPeerConnectionState.connected) connected.TrySetResult();
            if (state is RTCPeerConnectionState.failed or RTCPeerConnectionState.closed) connected.TrySetCanceled();
        };
        pc.onicecandidate += c => { if (c != null) signaling.Send("ice", c.toJSON()); };

        var offer = pc.createOffer();
        await pc.setLocalDescription(offer);
        signaling.Send("offer", offer.toJSON());

        var reader = Task.Run(async () =>
        {
            while (await signaling.ReceiveAsync(ct) is { } msg)
            {
                if (msg.Kind == "answer" && RTCSessionDescriptionInit.TryParse(msg.Payload, out var answer))
                    pc.setRemoteDescription(answer);
                else if (msg.Kind == "ice" && RTCIceCandidateInit.TryParse(msg.Payload, out var ice))
                    pc.addIceCandidate(ice);
            }
        }, ct);

        await connected.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);

        using var capture = new MonitorCapture();
        capture.Start(monitor.Handle);
        var proc = Process.GetCurrentProcess();
        var sw = Stopwatch.StartNew();
        long sent = 0, lastSent = 0, encodeTicks = 0;
        var lastCpu = proc.TotalProcessorTime;
        var lastReport = TimeSpan.Zero;
        var interval = TimeSpan.FromSeconds(1.0 / fps);
        var next = TimeSpan.Zero;

        while (!ct.IsCancellationRequested && (seconds == 0 || sw.Elapsed.TotalSeconds < seconds))
        {
            var delay = next - sw.Elapsed;
            if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
            next = sw.Elapsed + interval;

            using var frame = capture.Mailbox.Take();
            if (frame is null) continue;

            var rect = new Rectangle(0, 0, frame.Width, frame.Height);
            var data = frame.Bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            var pixels = new byte[data.Stride * data.Height];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            frame.Bitmap.UnlockBits(data);

            long t0 = Stopwatch.GetTimestamp();
            var encoded = encoder.EncodeVideo(frame.Width, frame.Height, pixels, VideoPixelFormatsEnum.Bgra, VpxCodec.Vp8);
            if (encoded is { Length: > 0 }) pc.SendVideo((uint)(VpxCodec.ClockRate / fps), encoded);
            encodeTicks += Stopwatch.GetTimestamp() - t0;
            sent++;

            if (sw.Elapsed - lastReport >= TimeSpan.FromSeconds(5))
            {
                var cpu = proc.TotalProcessorTime;
                double cpuPct = (cpu - lastCpu).TotalSeconds / (sw.Elapsed - lastReport).TotalSeconds / Environment.ProcessorCount * 100;
                double encMs = sent == lastSent ? 0 : encodeTicks * 1000.0 / Stopwatch.Frequency / (sent - lastSent);
                Console.WriteLine($"Host: {(sent - lastSent) / 5.0:F1} fps sent, encode {encMs:F1} ms/frame, CPU {cpuPct:F1}%");
                lastSent = sent; encodeTicks = 0; lastCpu = cpu; lastReport = sw.Elapsed;
            }
        }

        capture.Stop();
        pc.Close("done");
        Console.WriteLine($"Host: finished, {sent} frames sent");
        return 0;
    }
}
