using System.Drawing;
using RemoteDesktop.Spike.Input;

namespace RemoteDesktop.Spike.Tests;

public class CoordinateMapperTests
{
    [Theory]
    [InlineData(0, 1920)]
    [InlineData(1919, 1920)]
    [InlineData(960, 1920)]
    [InlineData(0, 3840)]
    [InlineData(3839, 3840)]
    [InlineData(1366, 2731)]
    public void Normalized_value_maps_back_to_same_pixel(int pixel, int size)
    {
        var desktop = new Rectangle(0, 0, size, 1080);
        var (nx, _) = CoordinateMapper.ToNormalizedAbsolute(new Point(pixel, 0), desktop);

        // Windows converts the normalized value back as floor(norm * size / 65536).
        Assert.Equal(pixel, nx * size / 65536);
    }

    [Fact]
    public void Normalization_respects_virtual_desktop_with_negative_origin()
    {
        var desktop = new Rectangle(-1920, 0, 3840, 1080);

        var (left, _) = CoordinateMapper.ToNormalizedAbsolute(new Point(-1920, 0), desktop);
        var (right, _) = CoordinateMapper.ToNormalizedAbsolute(new Point(1919, 0), desktop);

        Assert.Equal(0, left * 3840 / 65536);
        Assert.Equal(3839, right * 3840 / 65536);
    }

    [Fact]
    public void Pixels_outside_virtual_desktop_are_clamped()
    {
        var desktop = new Rectangle(0, 0, 1920, 1080);

        var (x, y) = CoordinateMapper.ToNormalizedAbsolute(new Point(99999, -5), desktop);

        Assert.InRange(x, 0, 65535);
        Assert.InRange(y, 0, 65535);
        Assert.Equal(1919, x * 1920 / 65536);
        Assert.Equal(0, y * 1080 / 65536);
    }

    [Fact]
    public void Fit_rectangle_letterboxes_wide_source_in_square_container()
    {
        var rect = CoordinateMapper.FitRectangle(new SizeF(400, 400), new SizeF(1920, 1080));

        Assert.Equal(400f, rect.Width, 3);
        Assert.Equal(225f, rect.Height, 3);
        Assert.Equal(87.5f, rect.Top, 3);
    }

    [Fact]
    public void Viewer_points_in_letterbox_margins_produce_no_input()
    {
        var monitor = new Rectangle(0, 0, 1920, 1080);
        var rect = CoordinateMapper.FitRectangle(new SizeF(400, 400), monitor.Size);

        Assert.Null(CoordinateMapper.ViewerToMonitorPixel(new PointF(200, rect.Top - 1), rect, monitor));
        Assert.Null(CoordinateMapper.ViewerToMonitorPixel(new PointF(200, rect.Bottom), rect, monitor));
        Assert.Null(CoordinateMapper.ViewerToMonitorPixel(new PointF(rect.Right, 200), rect, monitor));
    }

    [Fact]
    public void Viewer_edges_and_center_map_to_monitor_pixels_with_offset()
    {
        var monitor = new Rectangle(1920, 0, 2560, 1440);
        var rect = new RectangleF(0, 0, 640, 360);

        Assert.Equal(new Point(1920, 0), CoordinateMapper.ViewerToMonitorPixel(new PointF(0, 0), rect, monitor));
        Assert.Equal(new Point(1920 + 1280, 720), CoordinateMapper.ViewerToMonitorPixel(new PointF(320, 180), rect, monitor));
        Assert.Equal(new Point(1920 + 2559, 1439), CoordinateMapper.ViewerToMonitorPixel(new PointF(639.99f, 359.99f), rect, monitor));
    }
}
