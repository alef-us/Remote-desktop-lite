namespace RemoteDesktop.Spike.UI;

/// <summary>The only window that synthetic input is ever directed at. It records what it receives.</summary>
public sealed class InputTestForm : Form
{
    private readonly Panel _target = new() { BackColor = Color.LightSteelBlue, Dock = DockStyle.Fill };
    private readonly TextBox _text = new() { Dock = DockStyle.Top };
    private readonly Label _caption = new() { Dock = DockStyle.Top, Height = 28, Text = "Input test window (synthetic input is directed only here)" };

    public InputTestForm()
    {
        Text = "Input test target";
        Size = new Size(520, 360);
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        ShowInTaskbar = false;
        Controls.Add(_target);
        Controls.Add(_text);
        Controls.Add(_caption);

        _target.MouseMove += (_, e) => LastMoveClient = e.Location;
        _target.MouseDown += (_, e) => MouseDowns.Add(e.Button);
        _target.MouseUp += (_, e) => MouseUps.Add(e.Button);
        _target.MouseWheel += (_, e) => Wheels.Add(e.Delta);
        MouseWheel += (_, e) => Wheels.Add(e.Delta);
        _text.KeyDown += (_, e) => KeyDowns.Add(e.KeyData);
    }

    public Point? LastMoveClient { get; private set; }
    public List<MouseButtons> MouseDowns { get; } = [];
    public List<MouseButtons> MouseUps { get; } = [];
    public List<int> Wheels { get; } = [];
    public List<Keys> KeyDowns { get; } = [];

    public string TypedText => _text.Text;

    public Point TargetCenterClient => new(_target.Width / 2, _target.Height / 2);

    public Point TargetCenterScreen => _target.PointToScreen(TargetCenterClient);

    public void ResetRecords()
    {
        LastMoveClient = null;
        MouseDowns.Clear();
        MouseUps.Clear();
        Wheels.Clear();
        KeyDowns.Clear();
        _text.Clear();
    }

    public void FocusText()
    {
        _text.Focus();
        _text.SelectionStart = _text.TextLength;
    }
}
