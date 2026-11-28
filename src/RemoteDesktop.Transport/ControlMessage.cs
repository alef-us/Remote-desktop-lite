using System.Drawing;
using RemoteDesktop.Spike.Input;

namespace RemoteDesktop.Transport;

public sealed record ControlMessage(string Kind, int X = 0, int Y = 0, int Width = 0, int Height = 0,
    int Button = 0, bool Down = false, int Delta = 0, int Key = 0)
{
    public bool IsValid => Kind switch
    {
        "move" => Width is > 0 and <= 32768 && Height is > 0 and <= 32768 &&
            X >= 0 && X < Width && Y >= 0 && Y < Height,
        "button" => Button is >= 0 and <= 2,
        "wheel" => Delta is >= -1200 and <= 1200 && Delta != 0,
        "key" => Key is >= 1 and <= 254,
        "release" => true,
        _ => false
    };

    public InjectResult Apply(InputInjector injector, Rectangle monitor)
    {
        if (!IsValid) throw new InvalidDataException("Invalid remote input.");
        return Kind switch
        {
            "move" => injector.MoveToPixel(new Point(
                monitor.Left + (int)((long)X * monitor.Width / Width),
                monitor.Top + (int)((long)Y * monitor.Height / Height))),
            "button" => injector.Button((MouseButtonKind)Button, Down),
            "wheel" => injector.Wheel(Delta),
            "key" => injector.Key((ushort)Key, Down),
            "release" => Release(injector),
            _ => throw new InvalidDataException("Unknown remote input.")
        };
    }

    private static InjectResult Release(InputInjector injector)
    {
        injector.ReleaseAll();
        return injector.HeldCount == 0 ? InjectResult.Sent : InjectResult.Failed;
    }
}
