using RemoteDesktop.Spike.Capture;
using RemoteDesktop.Spike.Input;

namespace RemoteDesktop.Spike.UI;

/// <summary>Non-interactive preview: never forwards user input, so it cannot create an input/capture loop.</summary>
public sealed class PreviewControl : Control
{
    private CapturedFrame? _frame;
    private bool _unreported;

    public PreviewControl()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        BackColor = Color.Black;
        TabStop = false;
    }

    /// <summary>Raised after a new frame has been painted; argument is the frame's arrival timestamp.</summary>
    public event Action<long>? FramePainted;

    public Size SourceSize => _frame?.Bitmap.Size ?? Size.Empty;

    public RectangleF ImageRect => CoordinateMapper.FitRectangle(ClientSize, SourceSize);

    public void SetFrame(CapturedFrame frame)
    {
        var old = _frame;
        _frame = frame;
        _unreported = true;
        old?.Dispose();
        Invalidate();
    }

    public void ClearFrame()
    {
        var old = _frame;
        _frame = null;
        old?.Dispose();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Color.Black);
        var frame = _frame;
        if (frame == null) return;

        e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Low;
        e.Graphics.DrawImage(frame.Bitmap, ImageRect);
        if (_unreported)
        {
            _unreported = false;
            FramePainted?.Invoke(frame.ArrivedTimestamp);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _frame?.Dispose();
        base.Dispose(disposing);
    }
}
