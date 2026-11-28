using RemoteDesktop.Spike.Native;
using static RemoteDesktop.Spike.Native.NativeMethods;

namespace RemoteDesktop.Spike.UI;

/// <summary>A monitor identified by its device name, so bounds can be re-read after resolution/DPI changes.</summary>
public sealed record MonitorInfo(string DeviceName, bool Primary)
{
    public Rectangle? CurrentBounds => Find()?.Bounds;

    public nint Handle
    {
        get
        {
            var b = CurrentBounds;
            if (b is null) return 0;
            return MonitorFromPoint(new POINT { X = b.Value.Left + b.Value.Width / 2, Y = b.Value.Top + b.Value.Height / 2 },
                MONITOR_DEFAULTTONEAREST);
        }
    }

    public override string ToString()
    {
        var b = CurrentBounds;
        return b is null ? $"{DeviceName} (unavailable)" : $"{DeviceName}{(Primary ? " [primary]" : "")}  {b.Value.Width}x{b.Value.Height} @ {b.Value.X},{b.Value.Y}";
    }

    public static List<MonitorInfo> List() => Screen.AllScreens.Select(s => new MonitorInfo(s.DeviceName, s.Primary)).ToList();

    private Screen? Find() => Screen.AllScreens.FirstOrDefault(s => s.DeviceName == DeviceName);
}
