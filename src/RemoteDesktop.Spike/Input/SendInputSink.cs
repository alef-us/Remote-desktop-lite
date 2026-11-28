using System.Runtime.InteropServices;
using RemoteDesktop.Spike.Native;
using static RemoteDesktop.Spike.Native.NativeMethods;

namespace RemoteDesktop.Spike.Input;

/// <summary>SendInput-based sink. SendInput returns 0 when blocked (for example by UIPI for elevated windows).</summary>
public sealed class SendInputSink : IInputSink
{
    private static readonly HashSet<ushort> ExtendedKeys =
    [
        0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, // PgUp PgDn End Home arrows
        0x2D, 0x2E,                                     // Insert Delete
        0xA3, 0xA5, 0x5B, 0x5C, 0x6F, 0x90              // RCtrl RAlt LWin RWin Numpad/ NumLock
    ];

    public bool Send(InputEvent e, out int win32Error)
    {
        var input = new INPUT();
        switch (e.Kind)
        {
            case InputKind.MouseMove:
                input.type = INPUT_MOUSE;
                input.U.mi = new MOUSEINPUT
                {
                    dx = e.X,
                    dy = e.Y,
                    dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK
                };
                break;
            case InputKind.MouseButton:
                input.type = INPUT_MOUSE;
                input.U.mi = new MOUSEINPUT { dwFlags = ButtonFlag(e.Button, e.Down) };
                break;
            case InputKind.Wheel:
                input.type = INPUT_MOUSE;
                input.U.mi = new MOUSEINPUT { mouseData = e.Delta, dwFlags = MOUSEEVENTF_WHEEL };
                break;
            case InputKind.Key:
                input.type = INPUT_KEYBOARD;
                uint flags = e.Down ? 0u : KEYEVENTF_KEYUP;
                if (ExtendedKeys.Contains(e.VirtualKey)) flags |= KEYEVENTF_EXTENDEDKEY;
                input.U.ki = new KEYBDINPUT
                {
                    wVk = e.VirtualKey,
                    wScan = (ushort)MapVirtualKeyW(e.VirtualKey, 0),
                    dwFlags = flags
                };
                break;
        }

        uint sent = SendInput(1, [input], Marshal.SizeOf<INPUT>());
        win32Error = sent == 1 ? 0 : Marshal.GetLastWin32Error();
        return sent == 1;
    }

    private static uint ButtonFlag(MouseButtonKind button, bool down) => (button, down) switch
    {
        (MouseButtonKind.Left, true) => MOUSEEVENTF_LEFTDOWN,
        (MouseButtonKind.Left, false) => MOUSEEVENTF_LEFTUP,
        (MouseButtonKind.Right, true) => MOUSEEVENTF_RIGHTDOWN,
        (MouseButtonKind.Right, false) => MOUSEEVENTF_RIGHTUP,
        (MouseButtonKind.Middle, true) => MOUSEEVENTF_MIDDLEDOWN,
        _ => MOUSEEVENTF_MIDDLEUP
    };
}
