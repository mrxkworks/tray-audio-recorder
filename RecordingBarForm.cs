using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace TrayAudioRecorder;

/// <summary>
/// Small topmost recording bar: elapsed time, level meter, Pause/Resume and Stop. Shown without
/// activation so starting a recording with a hotkey does not pull focus away from the active app.
/// </summary>
internal sealed class RecordingBarForm : Form
{
    private readonly AudioRecorderEngine _engine;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly StateDot _dot;
    private readonly Label _stateLabel;
    private readonly Label _timeLabel;
    private readonly LevelMeter _meter;
    private readonly Button _pauseButton;
    private readonly Button _stopButton;
    private readonly ToolTip _tips = new();
    private float _displayPeak;

    public RecordingBarForm(
        AudioRecorderEngine engine,
        Action togglePause,
        Action stop,
        string pauseShortcut,
        string stopShortcut)
    {
        _engine = engine;
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(15, 23, 42);
        ClientSize = new Size(412, 58);
        Padding = new Padding(12, 8, 12, 8);
        Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);
        DoubleBuffered = true;
        Text = "Tray Audio Recorder — recording bar";

        _dot = new StateDot { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 2, 0) };
        _stateLabel = new Label
        {
            AutoSize = true,
            Text = "Recording",
            ForeColor = Color.White,
            BackColor = Color.FromArgb(15, 23, 42),
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 0, 6, 0),
        };
        _timeLabel = new Label
        {
            AutoSize = false,
            Width = 60,
            Height = 24,
            Text = "00:00",
            ForeColor = Color.FromArgb(226, 232, 240),
            BackColor = Color.FromArgb(15, 23, 42),
            Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 0, 6, 0),
        };
        _meter = new LevelMeter
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(2, 22, 10, 22),
            MinimumSize = new Size(56, 8),
        };
        _pauseButton = MakeBarButton("Pause", Color.FromArgb(51, 65, 85), Color.FromArgb(71, 85, 105));
        _stopButton = MakeBarButton("Stop", Color.FromArgb(220, 38, 38), Color.FromArgb(239, 68, 68));
        _pauseButton.Margin = new Padding(0, 0, 8, 0);
        _stopButton.Margin = new Padding(0);
        _pauseButton.Click += (_, _) => togglePause();
        _stopButton.Click += (_, _) => stop();

        _tips.SetToolTip(
            _pauseButton,
            string.IsNullOrWhiteSpace(pauseShortcut)
                ? "Pause or resume recording"
                : $"Pause or resume recording ({pauseShortcut})");
        _tips.SetToolTip(
            _stopButton,
            string.IsNullOrWhiteSpace(stopShortcut)
                ? "Stop and save the recording"
                : $"Stop and save the recording ({stopShortcut})");
        _tips.SetToolTip(_meter, "Output level");

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 6,
            RowCount = 1,
            BackColor = Color.FromArgb(15, 23, 42),
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 20f));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 62f));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.Controls.Add(_dot, 0, 0);
        layout.Controls.Add(_stateLabel, 1, 0);
        layout.Controls.Add(_timeLabel, 2, 0);
        layout.Controls.Add(_meter, 3, 0);
        layout.Controls.Add(_pauseButton, 4, 0);
        layout.Controls.Add(_stopButton, 5, 0);
        Controls.Add(layout);

        MouseEventHandler beginDrag = (_, e) =>
        {
            if (e.Button == MouseButtons.Left) NativeMethods.BeginWindowDrag(Handle);
        };
        MouseDown += beginDrag;
        layout.MouseDown += beginDrag;
        _dot.MouseDown += beginDrag;
        _stateLabel.MouseDown += beginDrag;
        _timeLabel.MouseDown += beginDrag;
        _meter.MouseDown += beginDrag;

        _timer = new System.Windows.Forms.Timer { Interval = 90 };
        _timer.Tick += (_, _) => RefreshUi();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW: keep the bar out of Alt+Tab.
            return cp;
        }
    }

    public void ShowForRecording()
    {
        if (_engine.State is not (RecorderState.Recording or RecorderState.Paused)) return;
        if (!Visible)
        {
            PlaceAtBottomRight();
            Show();
            RefreshUi();
        }
        if (!_timer.Enabled) _timer.Start();
    }

    public void HideBar()
    {
        _timer.Stop();
        if (Visible) Hide();
    }

    private void PlaceAtBottomRight()
    {
        Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
        int x = Math.Max(area.Left, area.Right - Width - 18);
        int y = Math.Max(area.Top, area.Bottom - Height - 18);
        Location = new Point(x, y);
    }

    private void RefreshUi()
    {
        RecorderState state = _engine.State;
        if (state is RecorderState.Idle or RecorderState.Encoding)
        {
            HideBar();
            return;
        }

        _dot.State = state;
        _stateLabel.Text = state == RecorderState.Paused ? "Paused" : "Recording";
        _timeLabel.Text = UiFormat.Duration(_engine.RecordedDuration);
        _pauseButton.Text = state == RecorderState.Paused ? "Resume" : "Pause";

        float peak = _engine.ConsumePeak();
        _displayPeak = Math.Max(peak, _displayPeak * 0.82f);
        if (state == RecorderState.Paused) _displayPeak *= 0.75f;
        if (_displayPeak < 0.0005f) _displayPeak = 0f;
        _meter.SetLevel(_displayPeak);
    }

    /// <summary>Refreshes the labels/meter from the engine; also used for off-screen test renders.</summary>
    internal void RefreshDisplay() => RefreshUi();

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible)
        {
            if (!_timer.Enabled) _timer.Start();
        }
        else
        {
            _timer.Stop();
            _displayPeak = 0f;
            _meter.SetLevel(0f);
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        ApplyRoundedRegion();
    }

    private void ApplyRoundedRegion()
    {
        if (Width <= 0 || Height <= 0) return;
        using var path = RoundedRectangle(new RectangleF(0, 0, Width, Height), 14f);
        var old = Region;
        Region = new Region(path);
        old?.Dispose();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(Color.FromArgb(51, 65, 85), 1f);
        using var path = RoundedRectangle(new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f), 14f);
        e.Graphics.DrawPath(pen, path);
    }

    private static GraphicsPath RoundedRectangle(RectangleF rect, float radius)
    {
        float d = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(rect.Left, rect.Top, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static Button MakeBarButton(string text, Color backColor, Color hoverColor)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlatStyle = FlatStyle.Flat,
            BackColor = backColor,
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            Cursor = Cursors.Hand,
            UseVisualStyleBackColor = false,
            TabStop = false,
            Padding = new Padding(10, 4, 10, 4),
            Margin = Padding.Empty,
            Anchor = AnchorStyles.None,
        };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = hoverColor;
        button.FlatAppearance.MouseDownBackColor = hoverColor;
        return button;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _tips.Dispose();
        }
        base.Dispose(disposing);
    }
}
