using System.Drawing;
using RemoteDesktop.Spike.Input;

namespace RemoteDesktop.Spike.Tests;

public class InputInjectorTests
{
    private sealed class FakeSink : IInputSink
    {
        public List<InputEvent> Events { get; } = [];
        public bool Accept { get; set; } = true;

        public bool Send(InputEvent input, out int win32Error)
        {
            win32Error = Accept ? 0 : 5;
            if (Accept) Events.Add(input);
            return Accept;
        }
    }

    private static (InputInjector Injector, InputGate Gate, FakeSink Sink) Create()
    {
        var sink = new FakeSink();
        var gate = new InputGate();
        return (new InputInjector(sink, gate, () => new Rectangle(0, 0, 1920, 1080)), gate, sink);
    }

    [Fact]
    public void Closed_gate_denies_everything_and_sends_nothing()
    {
        var (injector, _, sink) = Create();

        Assert.Equal(InjectResult.Denied, injector.MoveToPixel(new Point(10, 10)));
        Assert.Equal(InjectResult.Denied, injector.Button(MouseButtonKind.Left, true));
        Assert.Equal(InjectResult.Denied, injector.Wheel(120));
        Assert.Equal(InjectResult.Denied, injector.Key(0x41, true));
        Assert.Empty(sink.Events);
        Assert.Equal(0, injector.HeldCount);
    }

    [Fact]
    public void Closing_gate_releases_held_keys_and_buttons()
    {
        var (injector, gate, sink) = Create();
        gate.Open();
        injector.Key(0x10, true);
        injector.Button(MouseButtonKind.Left, true);
        sink.Events.Clear();

        gate.Close();

        Assert.Equal(0, injector.HeldCount);
        Assert.Contains(sink.Events, e => e is { Kind: InputKind.Key, VirtualKey: 0x10, Down: false });
        Assert.Contains(sink.Events, e => e is { Kind: InputKind.MouseButton, Button: MouseButtonKind.Left, Down: false });
    }

    [Fact]
    public void Released_keys_are_not_tracked_and_not_released_twice()
    {
        var (injector, gate, sink) = Create();
        gate.Open();
        injector.Key(0x41, true);
        injector.Key(0x41, false);
        sink.Events.Clear();

        gate.Close();

        Assert.Empty(sink.Events);
    }

    [Fact]
    public void Rejected_release_stays_tracked_so_it_can_be_retried()
    {
        var (injector, gate, sink) = Create();
        gate.Open();
        injector.Key(0x10, true);
        sink.Accept = false;

        gate.Close();
        Assert.Equal(1, injector.HeldCount);
        Assert.Equal(5, injector.LastWin32Error);

        sink.Accept = true;
        injector.ReleaseAll();
        Assert.Equal(0, injector.HeldCount);
    }

    [Fact]
    public void Failed_press_is_reported_and_not_tracked()
    {
        var (injector, gate, sink) = Create();
        gate.Open();
        sink.Accept = false;

        Assert.Equal(InjectResult.Failed, injector.Key(0x41, true));
        Assert.Equal(0, injector.HeldCount);
    }
}
