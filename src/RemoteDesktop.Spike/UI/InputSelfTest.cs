using RemoteDesktop.Spike.Input;
using RemoteDesktop.Spike.Native;
using static RemoteDesktop.Spike.Native.NativeMethods;

namespace RemoteDesktop.Spike.UI;

public enum TestStatus { Pass, Fail, NotRun }

public sealed record TestResult(string Name, TestStatus Status, string Detail);

/// <summary>
/// Local input self-test. Synthetic input goes only to <see cref="InputTestForm"/>, except cursor
/// positioning checks that move the pointer over the selected monitor. The cursor is restored afterwards.
/// </summary>
public sealed class InputSelfTest
{
    private const ushort VkShift = 0x10, VkControl = 0x11, VkLeft = 0x25, VkA = 0x41, VkB = 0x42;

    private readonly InputInjector _injector;
    private readonly InputGate _gate;
    private readonly Func<Rectangle?> _monitorBounds;
    private readonly PreviewControl _preview;
    private readonly List<TestResult> _results = [];

    public InputSelfTest(InputInjector injector, InputGate gate, Func<Rectangle?> monitorBounds, PreviewControl preview)
    {
        _injector = injector;
        _gate = gate;
        _monitorBounds = monitorBounds;
        _preview = preview;
    }

    public async Task<IReadOnlyList<TestResult>> RunAsync()
    {
        _results.Clear();
        var bounds = _monitorBounds();
        if (bounds is null)
        {
            Add("Setup", TestStatus.Fail, "Selected monitor is unavailable.");
            return _results;
        }

        GetCursorPos(out var savedCursor);
        bool wasOpen = _gate.IsOpen;
        using var form = new InputTestForm();
        try
        {
            _gate.Close();
            PlaceForm(form, bounds.Value);
            form.Show();
            await ForceForeground(form);

            await DeniedWhenClosed(form);
            _gate.Open();
            await MouseMoveAndButtons(form);
            await Wheel(form);
            await Keyboard(form);
            await MonitorPoints(bounds.Value);
            await ViewerMapping(bounds.Value);
            await ReleaseOnRevoke(form);
        }
        catch (Exception ex)
        {
            Add("Self-test", TestStatus.Fail, "Exception: " + ex.Message);
        }
        finally
        {
            _injector.ReleaseAll();
            if (wasOpen) _gate.Open(); else _gate.Close();
            SetCursorPos(savedCursor);
            form.Close();
        }

        AddNotRun(bounds.Value);
        return _results;
    }

    private async Task DeniedWhenClosed(InputTestForm form)
    {
        form.ResetRecords();
        GetCursorPos(out var before);
        var move = _injector.MoveToPixel(form.TargetCenterScreen);
        var down = _injector.Button(MouseButtonKind.Left, true);
        var key = _injector.Key(VkA, true);
        await Task.Delay(150);
        GetCursorPos(out var after);

        bool ok = move == InjectResult.Denied && down == InjectResult.Denied && key == InjectResult.Denied
                  && before.X == after.X && before.Y == after.Y && form.MouseDowns.Count == 0
                  && form.TypedText.Length == 0 && _injector.HeldCount == 0;
        Add("Input closed: nothing is sent", ok ? TestStatus.Pass : TestStatus.Fail,
            $"move={move}, down={down}, key={key}, cursor {before.X},{before.Y} -> {after.X},{after.Y}, held={_injector.HeldCount}");
    }

    private async Task MouseMoveAndButtons(InputTestForm form)
    {
        form.ResetRecords();
        var target = form.TargetCenterScreen;
        var move = _injector.MoveToPixel(target);
        await Task.Delay(150);
        GetCursorPos(out var p);
        var expectedClient = form.TargetCenterClient;
        var seen = form.LastMoveClient;
        bool moveOk = move == InjectResult.Sent && Near(p.X, target.X, 1) && Near(p.Y, target.Y, 1)
                      && seen is { } s && Near(s.X, expectedClient.X, 1) && Near(s.Y, expectedClient.Y, 1);
        Add("Mouse move into test window", moveOk ? TestStatus.Pass : TestStatus.Fail,
            $"target={target}, cursor={p.X},{p.Y}, window received {seen}, expected {expectedClient}");

        foreach (var (kind, button) in new[]
                 { (MouseButtonKind.Left, MouseButtons.Left), (MouseButtonKind.Right, MouseButtons.Right), (MouseButtonKind.Middle, MouseButtons.Middle) })
        {
            form.ResetRecords();
            _injector.MoveToPixel(target);
            _injector.Button(kind, true);
            await Task.Delay(60);
            _injector.Button(kind, false);
            await Task.Delay(100);
            bool ok = form.MouseDowns.Contains(button) && form.MouseUps.Contains(button);
            Add($"Mouse button: {kind}", ok ? TestStatus.Pass : TestStatus.Fail,
                $"down=[{string.Join(",", form.MouseDowns)}], up=[{string.Join(",", form.MouseUps)}]");
        }
    }

    private async Task Wheel(InputTestForm form)
    {
        form.ResetRecords();
        _injector.MoveToPixel(form.TargetCenterScreen);
        _injector.Wheel(120);
        await Task.Delay(100);
        _injector.Wheel(-120);
        await Task.Delay(100);
        bool ok = form.Wheels.Contains(120) && form.Wheels.Contains(-120);
        Add("Mouse wheel", ok ? TestStatus.Pass : TestStatus.Fail, $"deltas=[{string.Join(",", form.Wheels)}]");
    }

    private async Task Keyboard(InputTestForm form)
    {
        await ForceForeground(form);
        form.ResetRecords();
        form.FocusText();
        await Task.Delay(100);

        await Tap(VkA);
        _injector.Key(VkShift, true);
        await Tap(VkB);
        _injector.Key(VkShift, false);
        await Task.Delay(100);
        bool typed = form.TypedText == "aB";
        Add("Keys and Shift (typed text)", typed ? TestStatus.Pass : TestStatus.Fail,
            $"received '{form.TypedText}', expected 'aB'" + (typed ? "" : "; make sure the test window was active"));

        form.ResetRecords();
        form.FocusText();
        await Tap(VkA);
        _injector.Key(VkControl, true);
        await Tap(VkA);
        _injector.Key(VkControl, false);
        await Tap(VkB);
        await Task.Delay(100);
        // Ctrl+A selects all, so the next character replaces the previous one.
        bool combo = form.TypedText == "b";
        Add("Ctrl+A combination", combo ? TestStatus.Pass : TestStatus.Fail, $"received '{form.TypedText}', expected 'b'");

        form.ResetRecords();
        form.FocusText();
        await Tap(VkLeft);
        await Task.Delay(100);
        bool arrow = form.KeyDowns.Contains(Keys.Left);
        Add("Extended key (arrow)", arrow ? TestStatus.Pass : TestStatus.Fail, $"KeyDown=[{string.Join(",", form.KeyDowns)}]");
    }

    private async Task Tap(ushort vk)
    {
        _injector.Key(vk, true);
        await Task.Delay(40);
        _injector.Key(vk, false);
        await Task.Delay(40);
    }

    private async Task MonitorPoints(Rectangle b)
    {
        var points = new (string Name, Point P)[]
        {
            ("top left", new(b.Left, b.Top)),
            ("top right", new(b.Right - 1, b.Top)),
            ("bottom left", new(b.Left, b.Bottom - 1)),
            ("bottom right", new(b.Right - 1, b.Bottom - 1)),
            ("center", new(b.Left + b.Width / 2, b.Top + b.Height / 2)),
        };
        var failures = new List<string>();
        foreach (var (name, pt) in points)
        {
            _injector.MoveToPixel(pt);
            await Task.Delay(60);
            GetCursorPos(out var p);
            if (!Near(p.X, pt.X, 1) || !Near(p.Y, pt.Y, 1)) failures.Add($"{name}: expected {pt}, got {p.X},{p.Y}");
        }
        Add("Edges and centre of the selected monitor (cursor readback)",
            failures.Count == 0 ? TestStatus.Pass : TestStatus.Fail,
            failures.Count == 0 ? $"bounds={b}, tolerance ±1 px" : string.Join("; ", failures));
    }

    private async Task ViewerMapping(Rectangle b)
    {
        var viewerSize = new SizeF(800, 450);
        var rect = CoordinateMapper.FitRectangle(viewerSize, b.Size);
        var center = new PointF(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
        var mapped = CoordinateMapper.ViewerToMonitorPixel(center, rect, b);
        var outside = CoordinateMapper.ViewerToMonitorPixel(new PointF(rect.Left - 1, rect.Top + 1), rect, b);

        bool ok = mapped.HasValue && outside is null;
        string detail = $"viewer {viewerSize} -> centre {mapped}, outside image -> {(outside is null ? "no input" : outside.ToString())}";
        if (ok)
        {
            _injector.MoveToPixel(mapped!.Value);
            await Task.Delay(60);
            GetCursorPos(out var p);
            ok = Near(p.X, mapped.Value.X, 1) && Near(p.Y, mapped.Value.Y, 1);
            detail += $", cursor={p.X},{p.Y}";
        }
        Add("Viewer -> monitor coordinate mapping", ok ? TestStatus.Pass : TestStatus.Fail, detail);
    }

    private async Task ReleaseOnRevoke(InputTestForm form)
    {
        await ForceForeground(form);
        form.ResetRecords();
        _injector.MoveToPixel(form.TargetCenterScreen);
        _injector.Key(VkShift, true);
        _injector.Button(MouseButtonKind.Left, true);
        await Task.Delay(100);
        bool heldBefore = _injector.HeldCount == 2 && IsDown(VkShift) && IsDown(0x01);

        _gate.Close();
        await Task.Delay(150);
        bool released = _injector.HeldCount == 0 && !IsDown(VkShift) && !IsDown(0x01) && form.MouseUps.Contains(MouseButtons.Left);
        Add("Revoking permission releases held Shift and mouse button",
            heldBefore && released ? TestStatus.Pass : TestStatus.Fail,
            $"before revoke: held state={heldBefore}; after: held={_injector.HeldCount}, Shift={IsDown(VkShift)}, LButton={IsDown(0x01)}");
    }

    private void AddNotRun(Rectangle bounds)
    {
        GetDpiForMonitor(MonitorFromPoint(new POINT { X = bounds.Left + 1, Y = bounds.Top + 1 }, MONITOR_DEFAULTTONEAREST),
            MDT_EFFECTIVE_DPI, out uint dpi, out _);
        Add("DPI of the selected monitor (info)", TestStatus.Pass, $"{dpi} DPI ({dpi * 100 / 96}%); process is PerMonitorV2");
        Add("Different DPI / resolution change", TestStatus.NotRun, "Requires changing display settings manually; not run automatically.");
        Add("Monitor offset in the virtual desktop", TestStatus.NotRun,
            Screen.AllScreens.Length > 1 ? "Only the selected monitor is checked automatically." : "Only one monitor is available.");
        Add("Windows lock, Secure Desktop/UAC, elevated windows (UIPI)", TestStatus.NotRun, "Manual check only; no bypass is intended.");
    }

    private void Add(string name, TestStatus status, string detail) => _results.Add(new TestResult(name, status, detail));

    private static bool Near(int a, int b, int tolerance) => Math.Abs(a - b) <= tolerance;

    private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static void PlaceForm(Form form, Rectangle bounds)
    {
        form.Location = new Point(bounds.Left + bounds.Width / 2 - 260, bounds.Top + bounds.Height / 2 - 180);
    }

    private static async Task ForceForeground(Form form)
    {
        form.Activate();
        var foreground = GetForegroundWindow();
        uint fgThread = GetWindowThreadProcessId(foreground, out _);
        uint thisThread = GetCurrentThreadId();
        bool attached = fgThread != thisThread && AttachThreadInput(thisThread, fgThread, true);
        try { SetForegroundWindow(form.Handle); }
        finally { if (attached) AttachThreadInput(thisThread, fgThread, false); }
        await Task.Delay(200);
    }

    private static void SetCursorPos(POINT p) => Cursor.Position = new Point(p.X, p.Y);
}
