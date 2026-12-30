using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Media;
using System.Windows.Forms;

namespace TrayAudioRecorder;

/// <summary>A small coloured status dot for the recording bar.</summary>
internal sealed class StateDot : Control
{
    private RecorderState _state = RecorderState.Idle;

    public StateDot()
    {
        SetStyle(
            ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw,
            true);
        TabStop = false;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public RecorderState State
    {
        get => _state;
        set
        {
            if (_state == value) return;
            _state = value;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Color color = _state switch
        {
            RecorderState.Recording => Color.FromArgb(239, 68, 68),
            RecorderState.Paused => Color.FromArgb(245, 158, 11),
            RecorderState.Encoding => Color.FromArgb(139, 92, 246),
            _ => Color.FromArgb(100, 116, 139),
        };

        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        float size = Math.Max(7f, Math.Min(Width, Height) * 0.6f);
        float x = (Width - size) / 2f;
        float y = (Height - size) / 2f;

        using var halo = new SolidBrush(Color.FromArgb(46, color));
        e.Graphics.FillEllipse(halo, x - size * 0.22f, y - size * 0.22f, size * 1.44f, size * 1.44f);
        using var brush = new SolidBrush(color);
        e.Graphics.FillEllipse(brush, x, y, size, size);
    }
}

/// <summary>A compact segmented audio level meter.</summary>
internal sealed class LevelMeter : Control
{
    private float _level;

    public LevelMeter()
    {
        SetStyle(
            ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw,
            true);
        TabStop = false;
    }

    public void SetLevel(float level)
    {
        float clamped = float.IsFinite(level) ? Math.Clamp(level, 0f, 1.5f) : 0f;
        if (Math.Abs(clamped - _level) < 0.004f) return;
        _level = clamped;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = SmoothingMode.None;
        e.Graphics.Clear(Color.FromArgb(15, 23, 42));

        int count = Math.Clamp(Width / 6, 4, 32);
        float gap = 2f;
        float segWidth = (Width - gap * (count - 1)) / count;
        if (segWidth <= 0.5f) return;

        float display = MathF.Sqrt(Math.Clamp(_level, 0f, 1f));
        int lit = _level < 0.0003f ? 0 : (int)MathF.Round(display * count);

        using var offBrush = new SolidBrush(Color.FromArgb(30, 41, 59));
        using var greenBrush = new SolidBrush(Color.FromArgb(34, 197, 94));
        using var amberBrush = new SolidBrush(Color.FromArgb(245, 158, 11));
        using var redBrush = new SolidBrush(Color.FromArgb(239, 68, 68));

        float y = 1f;
        float height = Math.Max(3f, Height - 2f);
        for (int i = 0; i < count; i++)
        {
            float x = i * (segWidth + gap);
            Brush brush = offBrush;
            if (i < lit)
            {
                double fraction = count <= 1 ? 0 : i / (double)(count - 1);
                brush = fraction >= 0.86 ? redBrush : fraction >= 0.66 ? amberBrush : greenBrush;
            }
            e.Graphics.FillRectangle(brush, x, y, segWidth, height);
        }
    }
}

/// <summary>A keyboard-capture field for a single global shortcut.</summary>
internal sealed class HotkeyBox : Control
{
    private Hotkey _value = Hotkey.None;

    public HotkeyBox()
    {
        SetStyle(
            ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw
            | ControlStyles.Selectable | ControlStyles.StandardClick,
            true);
        TabStop = true;
        Cursor = Cursors.Hand;
        Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);
        AccessibleRole = AccessibleRole.StaticText;
    }

    public event EventHandler? ValueChanged;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Hotkey Value
    {
        get => _value.Clone();
        set
        {
            _value = (value ?? Hotkey.None).Clone();
            Invalidate();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left) Focus();
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        Invalidate();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (!Focused) return base.ProcessCmdKey(ref msg, keyData);
        return HandleKeyData(keyData) || base.ProcessCmdKey(ref msg, keyData);
    }

    /// <summary>Applies a key combination to the field. Returns true when it was consumed.</summary>
    internal bool HandleKeyData(Keys keyData)
    {
        Keys key = keyData & Keys.KeyCode;
        Keys modifiers = keyData & Keys.Modifiers;
        bool ctrl = (modifiers & Keys.Control) != 0;
        bool alt = (modifiers & Keys.Alt) != 0;
        bool shift = (modifiers & Keys.Shift) != 0;

        if (!ctrl && !alt && !shift)
        {
            if (key is Keys.Back or Keys.Delete)
            {
                SetValue(Hotkey.None);
                return true;
            }
            // Let Tab, Escape, Enter and friends navigate or activate the dialog buttons.
            return false;
        }

        if (HotkeyCatalog.IsSupported(key))
        {
            SetValue(Hotkey.Of(ctrl, alt, shift, key));
            return true;
        }

        SystemSounds.Beep.Play();
        return true;
    }

    private void SetValue(Hotkey value)
    {
        _value = value;
        Invalidate();
        ValueChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.Clear(Color.White);

        bool focused = Focused;
        Color fill = focused ? Color.FromArgb(239, 246, 255) : Color.White;
        Color border = focused ? Color.FromArgb(59, 130, 246) : Color.FromArgb(203, 213, 225);
        using (var fillBrush = new SolidBrush(fill))
            g.FillRectangle(fillBrush, ClientRectangle);
        using (var pen = new Pen(border, focused ? 2f : 1f))
        {
            if (focused) g.DrawRectangle(pen, 1f, 1f, Width - 2.5f, Height - 2.5f);
            else g.DrawRectangle(pen, 0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        }

        bool isSet = _value.IsSet;
        string text = isSet
            ? _value.ToString()
            : focused ? "Press a key combination…" : "Not set — click to record";
        Color textColor = isSet ? Color.FromArgb(15, 23, 42) : Color.FromArgb(100, 116, 139);
        TextRenderer.DrawText(
            g,
            text,
            Font,
            new Rectangle(10, 0, Math.Max(10, Width - 20), Height),
            textColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}

/// <summary>A white, bordered settings card with a bold heading and an auto-sized body.</summary>
internal sealed class SectionPanel : Panel
{
    private readonly Label _title;
    private readonly Control _content;
    private bool _inLayout;

    public SectionPanel(string title, Control content)
    {
        BackColor = Color.White;
        Margin = new Padding(0, 0, 0, 12);
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);

        _title = new Label
        {
            Text = title,
            AutoSize = true,
            Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
            ForeColor = Color.FromArgb(15, 23, 42),
            BackColor = Color.White,
            Margin = Padding.Empty,
        };
        _content = content;
        _content.BackColor = Color.White;
        Controls.Add(_content);
        Controls.Add(_title);
        Padding = new Padding(16, 12, 16, 14);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        // Setting Padding in the constructor can invoke a layout pass before the fields exist.
        if (_title is null || _content is null) return;
        if (_inLayout) return;
        _inLayout = true;
        try
        {
            _title.Location = new Point(Padding.Left, Padding.Top);
            int contentWidth = Math.Max(80, ClientSize.Width - Padding.Horizontal);
            _content.Width = contentWidth;
            int contentHeight = _content.GetPreferredSize(new Size(contentWidth, 0)).Height;
            _content.Bounds = new Rectangle(Padding.Left, _title.Bottom + 8, contentWidth, contentHeight);
            int wanted = _content.Bottom + Padding.Bottom;
            if (Height != wanted) Height = wanted;
        }
        finally
        {
            _inLayout = false;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(Color.FromArgb(226, 232, 240));
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }
}
