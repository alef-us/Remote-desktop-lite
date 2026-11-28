using Microsoft.Win32;
using RemoteDesktop.Spike.Capture;
using RemoteDesktop.Spike.Diagnostics;
using RemoteDesktop.Spike.Input;

namespace RemoteDesktop.Spike.UI;

public sealed class MainForm : Form
{
    private readonly ComboBox _monitors = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 330 };
    private readonly Button _capture = new() { Text = "Start capture", AutoSize = true };
    private readonly CheckBox _inputPermission = new()
    {
        Text = "Allow synthetic input", Appearance = Appearance.Button, AutoSize = true
    };
    private readonly Button _selfTest = new() { Text = "Input self-test", AutoSize = true };
    private readonly CheckBox _animation = new() { Text = "Animation (load)", AutoSize = true, Margin = new Padding(12, 6, 3, 3) };
    private readonly PreviewControl _preview = new() { Dock = DockStyle.Fill };
    private readonly Label _status = new() { Dock = DockStyle.Bottom, Height = 22, Text = "Ready. Capture stopped, input denied." };
    private readonly Label _metrics = new() { Dock = DockStyle.Bottom, Height = 22 };
    private readonly TextBox _log = new() { Dock = DockStyle.Bottom, Height = 130, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };
    private readonly ProgressBar _marquee = new() { Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 30, Width = 160, Visible = false };
    private readonly System.Windows.Forms.Timer _metricsTimer = new() { Interval = 1000 };

    private readonly InputGate _gate = new();
    private readonly InputInjector _injector;
    private readonly PerformanceSampler _perf = new();
    private readonly MonitorCapture _captureSession = new();
    private readonly List<TestResult> _results = [];
    private int _framePending;
    private bool _updatingPermission;

    public MainForm()
    {
        Text = "Remote Desktop Lite — spike: screen capture and input";
        Size = new Size(1000, 760);
        StartPosition = FormStartPosition.CenterScreen;
        _injector = new InputInjector(new SendInputSink(), _gate, () => SystemInformation.VirtualScreen);

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(4) };
        top.Controls.AddRange([new Label { Text = "Monitor:", AutoSize = true, Margin = new Padding(3, 7, 3, 3) },
            _monitors, _capture, _inputPermission, _selfTest, _animation, _marquee]);
        Controls.Add(_preview);
        Controls.Add(_log);
        Controls.Add(_metrics);
        Controls.Add(_status);
        Controls.Add(top);

        RefreshMonitors();
        _monitors.SelectedIndexChanged += (_, _) => { if (_captureSession.IsRunning) StopCapture("Monitor changed: capture stopped."); };
        _capture.Click += (_, _) => { if (_captureSession.IsRunning) StopCapture("Capture stopped."); else StartCapture(); };
        _inputPermission.CheckedChanged += OnPermissionChanged;
        _selfTest.Click += async (_, _) => await RunSelfTestAsync();
        _animation.CheckedChanged += (_, _) => _marquee.Visible = _animation.Checked;
        _gate.Changed += open => BeginInvokeSafe(() =>
        {
            _updatingPermission = true;
            _inputPermission.Checked = open;
            _updatingPermission = false;
            Log(open ? "Synthetic input allowed by the user." : "Synthetic input denied; held keys and buttons released.");
        });

        _captureSession.FrameAvailable += OnFrameAvailable;
        _captureSession.Faulted += message => BeginInvokeSafe(() => OnCaptureFaulted(message));
        _preview.FramePainted += _perf.RecordPresented;
        _metricsTimer.Tick += (_, _) => UpdateMetrics();
        _metricsTimer.Start();

        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        FormClosing += (_, _) =>
        {
            _gate.Close();
            _captureSession.Stop();
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        };
    }

    public MonitorInfo? SelectedMonitor => _monitors.SelectedItem as MonitorInfo;

    public bool IsCapturing => _captureSession.IsRunning;

    public long FramesCaptured => _captureSession.FramesCaptured;

    public IReadOnlyList<TestResult> Results => _results;

    public void SelectPrimaryMonitor()
    {
        for (int i = 0; i < _monitors.Items.Count; i++)
            if (_monitors.Items[i] is MonitorInfo { Primary: true }) { _monitors.SelectedIndex = i; return; }
    }

    public void SetAnimation(bool on) => _animation.Checked = on;

    public bool StartCapture()
    {
        var monitor = SelectedMonitor;
        if (monitor is null || monitor.Handle == 0)
        {
            SetStatus("Monitor unavailable.");
            return false;
        }
        try
        {
            _captureSession.Start(monitor.Handle);
            _capture.Text = "Stop capture";
            SetStatus($"Capture started: {monitor}.");
            Log("Capture started.");
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.ToString();
            SetStatus("Failed to start capture: " + ex.Message);
            Log("Capture start error: " + ex);
            return false;
        }
    }

    public void StopCapture(string reason)
    {
        _captureSession.Stop();
        _preview.ClearFrame();
        _capture.Text = "Start capture";
        SetStatus(reason);
        Log(reason);
    }

    public async Task<IReadOnlyList<TestResult>> RunSelfTestAsync()
    {
        _selfTest.Enabled = false;
        SetStatus("Input self-test running - do not touch the mouse or keyboard...");
        try
        {
            var test = new InputSelfTest(_injector, _gate, () => SelectedMonitor?.CurrentBounds, _preview);
            var results = await test.RunAsync();
            _results.Clear();
            _results.AddRange(results);
            foreach (var r in results) Log($"[{r.Status}] {r.Name}: {r.Detail}");
            int failed = results.Count(r => r.Status == TestStatus.Fail);
            SetStatus(failed == 0 ? "Input self-test: no failures." : $"Input self-test: {failed} failure(s).");
            return results;
        }
        finally
        {
            _selfTest.Enabled = true;
        }
    }

    public SoakSummary? LastSoak { get; private set; }

    public string? LastError { get; private set; }

    /// <summary>Samples local performance for the given time while capture is running.</summary>
    public async Task<SoakSummary> SoakAsync(int seconds)
    {
        _perf.Sample(_captureSession.Mailbox.Dropped);
        long startFrames = _captureSession.FramesCaptured;
        double wsStart = System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / 1048576.0;
        var cpuSamples = new List<double>();
        for (int i = 0; i < seconds; i++)
        {
            await Task.Delay(1000);
            cpuSamples.Add(_perf.Sample(_captureSession.Mailbox.Dropped).CpuPercent);
        }
        var (ageAvg, ageMax, peak) = _perf.Totals();
        long frames = _captureSession.FramesCaptured - startFrames;
        double wsEnd = System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / 1048576.0;
        LastSoak = new SoakSummary(seconds, frames, frames / (double)Math.Max(1, seconds), ageAvg, ageMax,
            cpuSamples.Count == 0 ? 0 : cpuSamples.Average(), wsStart, wsEnd, peak, _captureSession.Mailbox.Dropped);
        return LastSoak;
    }

    private void OnPermissionChanged(object? sender, EventArgs e)
    {
        if (_updatingPermission) return;
        if (_inputPermission.Checked) _gate.Open(); else _gate.Close();
    }

    private void OnFrameAvailable()
    {
        if (Interlocked.Exchange(ref _framePending, 1) == 1) return;
        BeginInvokeSafe(() =>
        {
            Interlocked.Exchange(ref _framePending, 0);
            var frame = _captureSession.Mailbox.Take();
            if (frame != null) _preview.SetFrame(frame);
        });
    }

    private void OnCaptureFaulted(string message)
    {
        _capture.Text = "Start capture";
        _preview.ClearFrame();
        SetStatus("Capture interrupted: " + message);
        Log("Capture interrupted: " + message);
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
        {
            _gate.Close();
            SetStatus("Session locked/disconnected: input denied and will not resume by itself. Allow it again manually.");
            Log($"Windows session event: {e.Reason}.");
        }
        else if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect)
        {
            Log($"Windows session event: {e.Reason}. Input stays denied until allowed manually.");
        }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => BeginInvokeSafe(() =>
    {
        var selected = SelectedMonitor?.DeviceName;
        RefreshMonitors(selected);
        Log("Display settings changed; monitor list refreshed.");
        if (_captureSession.IsRunning && SelectedMonitor?.CurrentBounds is null)
            StopCapture("Selected monitor is no longer available: capture stopped.");
    });

    private void RefreshMonitors(string? keep = null)
    {
        _monitors.Items.Clear();
        foreach (var m in MonitorInfo.List()) _monitors.Items.Add(m);
        int index = _monitors.Items.Cast<MonitorInfo>().ToList().FindIndex(m => m.DeviceName == keep);
        _monitors.SelectedIndex = index >= 0 ? index : Math.Max(0, _monitors.Items.Cast<MonitorInfo>().ToList().FindIndex(m => m.Primary));
    }

    private void UpdateMetrics()
    {
        var s = _perf.Sample(_captureSession.Mailbox.Dropped);
        _metrics.Text = _captureSession.IsRunning
            ? $"FPS {s.Fps:F1} | frame age before paint: avg {s.AgeAvgMs:F1} ms, max {s.AgeMaxMs:F1} ms | CPU {s.CpuPercent:F1}% | memory {s.WorkingSetMb:F0} MB | frames {_captureSession.FramesCaptured}, replaced {s.Dropped}"
            : "Metrics are shown during capture (local only; not remote-session latency; GPU is not measured).";
    }

    private void SetStatus(string text) => _status.Text = text;

    private void Log(string message)
    {
        _log.AppendText($"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}");
    }

    private void BeginInvokeSafe(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(action); } catch (ObjectDisposedException) { } catch (InvalidOperationException) { }
    }
}
