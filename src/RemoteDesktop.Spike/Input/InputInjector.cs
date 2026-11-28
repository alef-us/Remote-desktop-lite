using System.Drawing;

namespace RemoteDesktop.Spike.Input;

public enum MouseButtonKind { Left, Right, Middle }

public enum InputKind { MouseMove, MouseButton, Wheel, Key }

/// <summary>Low-level synthetic input event. Mouse coordinates are normalized 0..65535 over the virtual desktop.</summary>
public readonly record struct InputEvent(
    InputKind Kind, int X = 0, int Y = 0, MouseButtonKind Button = default, bool Down = false, int Delta = 0, ushort VirtualKey = 0);

public enum InjectResult { Sent, Denied, Failed }

public interface IInputSink
{
    /// <summary>Returns true when the event was accepted by the OS.</summary>
    bool Send(InputEvent input, out int win32Error);
}

/// <summary>
/// Sends synthetic input only while the gate is open and remembers pressed keys/buttons,
/// so that <see cref="ReleaseAll"/> can leave no stuck input behind.
/// </summary>
public sealed class InputInjector
{
    private readonly IInputSink _sink;
    private readonly InputGate _gate;
    private readonly Func<Rectangle> _virtualDesktop;
    private readonly HashSet<ushort> _heldKeys = [];
    private readonly HashSet<MouseButtonKind> _heldButtons = [];
    private readonly object _lock = new();

    public InputInjector(IInputSink sink, InputGate gate, Func<Rectangle> virtualDesktop)
    {
        _sink = sink;
        _gate = gate;
        _virtualDesktop = virtualDesktop;
        _gate.Changed += open => { if (!open) ReleaseAll(); };
    }

    public int LastWin32Error { get; private set; }

    public int HeldCount { get { lock (_lock) return _heldKeys.Count + _heldButtons.Count; } }

    public InjectResult MoveToPixel(Point pixel)
    {
        if (!_gate.IsOpen) return InjectResult.Denied;
        var (x, y) = CoordinateMapper.ToNormalizedAbsolute(pixel, _virtualDesktop());
        return Send(new InputEvent(InputKind.MouseMove, X: x, Y: y));
    }

    public InjectResult Button(MouseButtonKind button, bool down)
    {
        if (!_gate.IsOpen) return InjectResult.Denied;
        lock (_lock)
        {
            var result = Send(new InputEvent(InputKind.MouseButton, Button: button, Down: down));
            if (result == InjectResult.Sent)
            {
                if (down) _heldButtons.Add(button); else _heldButtons.Remove(button);
            }
            return result;
        }
    }

    public InjectResult Wheel(int delta)
    {
        if (!_gate.IsOpen) return InjectResult.Denied;
        return Send(new InputEvent(InputKind.Wheel, Delta: delta));
    }

    public InjectResult Key(ushort virtualKey, bool down)
    {
        if (!_gate.IsOpen) return InjectResult.Denied;
        lock (_lock)
        {
            var result = Send(new InputEvent(InputKind.Key, Down: down, VirtualKey: virtualKey));
            if (result == InjectResult.Sent)
            {
                if (down) _heldKeys.Add(virtualKey); else _heldKeys.Remove(virtualKey);
            }
            return result;
        }
    }

    /// <summary>Releases everything this injector pressed. Intentionally not gated: it must work after revocation.</summary>
    public void ReleaseAll()
    {
        lock (_lock)
        {
            foreach (var key in _heldKeys.ToArray())
            {
                if (Send(new InputEvent(InputKind.Key, Down: false, VirtualKey: key)) == InjectResult.Sent)
                    _heldKeys.Remove(key);
            }
            foreach (var button in _heldButtons.ToArray())
            {
                if (Send(new InputEvent(InputKind.MouseButton, Button: button, Down: false)) == InjectResult.Sent)
                    _heldButtons.Remove(button);
            }
        }
    }

    private InjectResult Send(InputEvent input)
    {
        bool ok = _sink.Send(input, out int error);
        if (!ok) LastWin32Error = error;
        return ok ? InjectResult.Sent : InjectResult.Failed;
    }
}
