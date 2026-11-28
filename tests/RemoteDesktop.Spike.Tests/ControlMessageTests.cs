using System.Drawing;
using RemoteDesktop.Spike.Input;
using RemoteDesktop.Transport;

namespace RemoteDesktop.Spike.Tests;

public sealed class ControlMessageTests
{
    private sealed class Sink : IInputSink
    {
        public readonly List<InputEvent> Events = [];
        public bool Send(InputEvent input, out int win32Error)
        {
            win32Error = 0;
            Events.Add(input);
            return true;
        }
    }

    [Fact]
    public void RemoteCoordinatesPreserveMonitorOffsetAndInputReleaseOnLoss()
    {
        var sink = new Sink();
        var gate = new InputGate();
        var monitor = new Rectangle(-1920, 0, 1920, 1080);
        var desktop = new Rectangle(-1920, 0, 3840, 1080);
        var injector = new InputInjector(sink, gate, () => desktop);
        Assert.Equal(InjectResult.Denied, new ControlMessage("key", Key: 16, Down: true).Apply(injector, monitor));
        Assert.Empty(sink.Events);
        gate.Open();
        new ControlMessage("move", X: 400, Y: 225, Width: 800, Height: 450).Apply(injector, monitor);
        var expected = CoordinateMapper.ToNormalizedAbsolute(new Point(-960, 540), desktop);
        Assert.Equal(expected.X, sink.Events[0].X);
        Assert.Equal(expected.Y, sink.Events[0].Y);
        new ControlMessage("key", Key: 16, Down: true).Apply(injector, monitor);
        new ControlMessage("button", Button: 0, Down: true).Apply(injector, monitor);
        Assert.Equal(2, injector.HeldCount);
        gate.Close();
        Assert.Equal(0, injector.HeldCount);
        Assert.Equal(2, sink.Events.Count(e => !e.Down && e.Kind is InputKind.Key or InputKind.MouseButton));
    }

    [Theory]
    [InlineData("move", -1, 0, 800, 450, 0)]
    [InlineData("move", 800, 0, 800, 450, 0)]
    [InlineData("move", 0, 0, 0, 450, 0)]
    [InlineData("button", 0, 0, 0, 0, 3)]
    [InlineData("unknown", 0, 0, 0, 0, 0)]
    public void MalformedControlIsRejected(string kind, int x, int y, int width, int height, int button)
    {
        var message = new ControlMessage(kind, x, y, width, height, button);
        Assert.False(message.IsValid);
        var injector = new InputInjector(new Sink(), new InputGate(), () => new Rectangle(0, 0, 100, 100));
        Assert.Throws<InvalidDataException>(() => message.Apply(injector, new Rectangle(0, 0, 100, 100)));
    }
}
