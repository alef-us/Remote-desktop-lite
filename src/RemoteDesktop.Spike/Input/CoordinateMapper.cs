using System.Drawing;

namespace RemoteDesktop.Spike.Input;

/// <summary>Pure coordinate math; all values are physical pixels (the process is per-monitor DPI aware).</summary>
public static class CoordinateMapper
{
    /// <summary>Letterboxed rectangle where an image of <paramref name="source"/> size is shown inside <paramref name="container"/>.</summary>
    public static RectangleF FitRectangle(SizeF container, SizeF source)
    {
        if (container.Width <= 0 || container.Height <= 0 || source.Width <= 0 || source.Height <= 0)
            return RectangleF.Empty;

        float scale = Math.Min(container.Width / source.Width, container.Height / source.Height);
        float w = source.Width * scale;
        float h = source.Height * scale;
        return new RectangleF((container.Width - w) / 2f, (container.Height - h) / 2f, w, h);
    }

    /// <summary>
    /// Maps a point in the viewer to a pixel of the monitor. Returns null for points outside the displayed image,
    /// so letterbox margins never produce input.
    /// </summary>
    public static Point? ViewerToMonitorPixel(PointF viewerPoint, RectangleF imageRect, Rectangle monitorBounds)
    {
        if (imageRect.Width <= 0 || imageRect.Height <= 0 || monitorBounds.Width <= 0 || monitorBounds.Height <= 0)
            return null;
        if (viewerPoint.X < imageRect.Left || viewerPoint.Y < imageRect.Top
            || viewerPoint.X >= imageRect.Right || viewerPoint.Y >= imageRect.Bottom)
            return null;

        double rx = (viewerPoint.X - imageRect.Left) / imageRect.Width;
        double ry = (viewerPoint.Y - imageRect.Top) / imageRect.Height;
        int px = Math.Clamp((int)Math.Floor(rx * monitorBounds.Width), 0, monitorBounds.Width - 1);
        int py = Math.Clamp((int)Math.Floor(ry * monitorBounds.Height), 0, monitorBounds.Height - 1);
        return new Point(monitorBounds.X + px, monitorBounds.Y + py);
    }

    /// <summary>
    /// Converts a physical pixel to the 0..65535 range used by MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK.
    /// The pixel centre is used so that the system's floor(norm * size / 65536) returns the same pixel.
    /// </summary>
    public static (int X, int Y) ToNormalizedAbsolute(Point pixel, Rectangle virtualDesktop)
    {
        int x = Math.Clamp(pixel.X, virtualDesktop.Left, virtualDesktop.Right - 1);
        int y = Math.Clamp(pixel.Y, virtualDesktop.Top, virtualDesktop.Bottom - 1);
        return (Normalize(x - virtualDesktop.Left, virtualDesktop.Width),
                Normalize(y - virtualDesktop.Top, virtualDesktop.Height));
    }

    private static int Normalize(int offset, int size)
        => Math.Clamp((int)Math.Round((offset + 0.5) * 65536.0 / size - 0.5), 0, 65535);
}
