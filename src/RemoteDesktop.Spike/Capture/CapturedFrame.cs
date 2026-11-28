using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace RemoteDesktop.Spike.Capture;

/// <summary>A captured frame converted to a GDI bitmap. Owner must dispose it.</summary>
public sealed class CapturedFrame : IDisposable
{
    public CapturedFrame(Bitmap bitmap, TimeSpan systemRelativeTime, long arrivedTimestamp)
    {
        Bitmap = bitmap;
        SystemRelativeTime = systemRelativeTime;
        ArrivedTimestamp = arrivedTimestamp;
    }

    public Bitmap Bitmap { get; }

    public int Width => Bitmap.Width;

    public int Height => Bitmap.Height;

    /// <summary>Capture time reported by Windows Graphics Capture (system relative time).</summary>
    public TimeSpan SystemRelativeTime { get; }

    /// <summary><see cref="System.Diagnostics.Stopwatch.GetTimestamp"/> when the frame reached the app.</summary>
    public long ArrivedTimestamp { get; }

    public void Dispose() => Bitmap.Dispose();

    public static unsafe Bitmap CreateBitmap(int width, int height, nint source, int sourcePitch)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            int rowBytes = width * 4;
            for (int y = 0; y < height; y++)
            {
                Buffer.MemoryCopy(
                    (byte*)source + (long)y * sourcePitch,
                    (byte*)data.Scan0 + (long)y * data.Stride,
                    data.Stride, rowBytes);
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
        return bitmap;
    }
}

/// <summary>Single-slot mailbox: a new frame replaces (and disposes) an unread one, so frames never queue up.</summary>
public sealed class FrameMailbox
{
    private CapturedFrame? _latest;
    private long _dropped;

    public long Dropped => Interlocked.Read(ref _dropped);

    public void Post(CapturedFrame frame)
    {
        var old = Interlocked.Exchange(ref _latest, frame);
        if (old != null)
        {
            Interlocked.Increment(ref _dropped);
            old.Dispose();
        }
    }

    public CapturedFrame? Take() => Interlocked.Exchange(ref _latest, null);

    public void Clear() => Interlocked.Exchange(ref _latest, null)?.Dispose();
}
