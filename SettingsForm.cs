using System.Diagnostics;
using System.Windows.Forms;

namespace TrayAudioRecorder;

internal sealed class DeviceChoice
{
    public DeviceChoice(string id, string rawName, string display)
    {
        Id = id;
        RawName = rawName;
        Display = display;
    }

    public string Id { get; }
    public string RawName { get; }
    public string Display { get; }
    public override string ToString() => Display;
}

internal sealed class FormatChoice
{
    public FormatChoice(RecordingFileFormat fileFormat, WavEncoding wavEncoding, int mp3BitrateKbps, string display)
    {
        FileFormat = fileFormat;
        WavEncoding = wavEncoding;
        Mp3BitrateKbps = mp3BitrateKbps;
        Display = display;
    }

    public RecordingFileFormat FileFormat { get; }
    public WavEncoding WavEncoding { get; }
    public int Mp3BitrateKbps { get; }
    public string Display { get; }
    public override string ToString() => Display;
}

/// <summary>The modeless settings window opened by clicking the tray icon.</summary>
internal sealed class SettingsForm : Form
{
    private static readonly Color Ink = Color.FromArgb(15, 23, 42);
    private static readonly Color Muted = Color.FromArgb(71, 85, 105);
    private static readonly Color Subtle = Color.FromArgb(100, 116, 139);
    private static readonly Color Line = Color.FromArgb(226, 232, 240);
    private static readonly Color Canvas = Color.FromArgb(241, 245, 249);

    private readonly RecorderApplicationContext _app;
    private readonly AppSettings _working;
    private readonly AudioRecorderEngine _engine;
    private readonly Icon _formIcon;
    private readonly ToolTip _tips;
    private readonly System.Windows.Forms.Timer _statusTimer;

    private readonly Panel _cardsPanel;
    private readonly Panel _cards;
    private readonly Label _statusLabel;
    private readonly Panel _footer;
    private readonly Button _openFolderButton;
    private readonly Button _cancelButton;
    private readonly Button _saveButton;

    private readonly HotkeyBox _startStopBox;
    private readonly HotkeyBox _pauseBox;
    private readonly HotkeyBox _settingsBox;
    private readonly TextBox _outputDirBox;
    private readonly TextBox _prefixBox;
    private readonly ComboBox _deviceBox;
    private readonly ComboBox _formatBox;
    private readonly NumericUpDown _silenceBox;
    private readonly CheckBox _notifyCheck;
    private readonly CheckBox _barCheck;
    private readonly CheckBox _autoStartCheck;
    private readonly CheckBox _startWithWindowsCheck;
    private readonly ToolTip _checkTips;

    // The app explicitly calls Activate() after Show(), so the real Settings window still comes to
    // the foreground when opened from the tray. Keeping Show() itself non-activating lets the UI
    // smoke test display this form off-screen without pulling focus away from the user's work.
    protected override bool ShowWithoutActivation => true;

    public SettingsForm(RecorderApplicationContext app, AppSettings initial, AudioRecorderEngine engine)
    {
        _app = app;
        _working = initial.Clone();
        _engine = engine;
        _formIcon = TrayIconFactory.Create(RecorderState.Idle);
        _tips = new ToolTip { AutoPopDelay = 15000, InitialDelay = 450, ReshowDelay = 100, ShowAlways = true };
        _checkTips = new ToolTip { AutoPopDelay = 15000, InitialDelay = 450, ReshowDelay = 100, ShowAlways = true };

        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Tray Audio Recorder — Settings";
        Icon = _formIcon;
        ClientSize = new Size(680, 740);
        MinimumSize = new Size(560, 420);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = true;
        BackColor = Canvas;
        ForeColor = Ink;
        Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);
        DoubleBuffered = true;

        // ── Header ───────────────────────────────────────────────────────────
        var header = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Margin = Padding.Empty };
        header.Paint += (_, e) =>
        {
            using var pen = new Pen(Line);
            e.Graphics.DrawLine(pen, 0, header.Height - 1, header.Width, header.Height - 1);
        };

        var iconBox = new PictureBox
        {
            Size = new Size(42, 42),
            Location = new Point(22, 19),
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.White,
            TabStop = false,
        };
        using (var idleIcon = TrayIconFactory.Create(RecorderState.Idle))
            iconBox.Image = idleIcon.ToBitmap();

        var titleLabel = new Label
        {
            Text = "Tray Audio Recorder",
            AutoSize = true,
            Font = new Font("Segoe UI", 16f, FontStyle.Bold),
            ForeColor = Ink,
            BackColor = Color.White,
            Location = new Point(72, 12),
        };
        var subtitleLabel = new Label
        {
            Text = "Records what your PC is playing — no microphone needed.",
            AutoSize = true,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular),
            ForeColor = Muted,
            BackColor = Color.White,
            Location = new Point(74, 46),
        };
        _statusLabel = new Label
        {
            Text = "Ready",
            AutoSize = true,
            Font = new Font("Segoe UI", 9.25f, FontStyle.Bold),
            ForeColor = Subtle,
            BackColor = Color.White,
            TextAlign = ContentAlignment.MiddleRight,
        };
        header.Controls.Add(iconBox);
        header.Controls.Add(titleLabel);
        header.Controls.Add(subtitleLabel);
        header.Controls.Add(_statusLabel);
        header.Resize += (_, _) =>
        {
            _statusLabel.Location = new Point(
                Math.Max(74, header.ClientSize.Width - _statusLabel.Width - 24),
                30);
        };
        header.Height = 78;

        // ── Scrollable cards area ────────────────────────────────────────────
        _cardsPanel = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = Canvas,
            Margin = Padding.Empty,
        };
        _cards = new Panel
        {
            AutoSize = false,
            BackColor = Canvas,
            Location = new Point(20, 14),
            Margin = Padding.Empty,
        };
        _cardsPanel.Controls.Add(_cards);
        _cardsPanel.Resize += (_, _) => LayoutCards();

        // ── Shortcuts card ───────────────────────────────────────────────────
        _startStopBox = new HotkeyBox
        {
            Height = 32,
            Value = _working.StartStopHotkey,
            AccessibleName = "Start or stop recording shortcut",
        };
        _pauseBox = new HotkeyBox
        {
            Height = 32,
            Value = _working.PauseResumeHotkey,
            AccessibleName = "Pause or resume recording shortcut",
        };
        _settingsBox = new HotkeyBox
        {
            Height = 32,
            Value = _working.OpenSettingsHotkey,
            AccessibleName = "Open settings shortcut",
        };
        _tips.SetToolTip(_startStopBox, "Click, then press a key combination. Backspace clears it.");
        _tips.SetToolTip(_pauseBox, "Click, then press a key combination. Backspace clears it.");
        _tips.SetToolTip(_settingsBox, "Click, then press a key combination. Backspace clears it.");

        var shortcutTable = NewTable();
        AddRow(shortcutTable, "Start / stop recording", _startStopBox);
        AddRow(shortcutTable, "Pause / resume recording", _pauseBox);
        AddRow(shortcutTable, "Open settings", _settingsBox, last: true);
        AddNote(shortcutTable, "Click a shortcut box and press the new keys. Backspace clears a shortcut.");
        _cards.Controls.Add(new SectionPanel("Shortcuts", shortcutTable));

        // ── Output card ──────────────────────────────────────────────────────
        _outputDirBox = new TextBox
        {
            Text = _working.OutputDirectory,
            BorderStyle = BorderStyle.FixedSingle,
            AutoSize = false,
            Height = 30,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular),
            AccessibleName = "Output folder",
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 8, 0),
        };
        var browseButton = MakeRowButton("Browse…");
        browseButton.AccessibleName = "Browse for output folder";
        browseButton.Click += (_, _) => BrowseForFolder();
        var folderHolder = MakeInlineHolder(_outputDirBox, browseButton, 32);

        _prefixBox = new TextBox
        {
            Text = _working.FileNamePrefix,
            BorderStyle = BorderStyle.FixedSingle,
            AutoSize = false,
            Height = 30,
            MaxLength = 64,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular),
            AccessibleName = "File name prefix",
        };

        var outputTable = NewTable();
        AddRow(outputTable, "Output folder", folderHolder);
        AddRow(outputTable, "File name prefix", _prefixBox, last: true);
        AddNote(outputTable, "Files: <prefix>_<date>_<time>.wav or .mp3 — e.g. recording_2026-12-30_14-05-09.mp3");
        _cards.Controls.Add(new SectionPanel("Output", outputTable));

        // ── Audio card ───────────────────────────────────────────────────────
        _deviceBox = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            FlatStyle = FlatStyle.Standard,
            IntegralHeight = false,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular),
            AccessibleName = "Audio source",
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 8, 0),
        };
        var refreshButton = MakeRowButton("Refresh");
        refreshButton.AccessibleName = "Refresh list of output devices";
        refreshButton.Click += (_, _) =>
        {
            string? selectedId = (_deviceBox.SelectedItem as DeviceChoice)?.Id;
            LoadDeviceChoices(selectedId);
        };
        var deviceHolder = MakeInlineHolder(_deviceBox, refreshButton, 32);

        _formatBox = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            FlatStyle = FlatStyle.Standard,
            IntegralHeight = false,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular),
            AccessibleName = "Recording format",
        };
        foreach (FormatChoice choice in formatChoices) _formatBox.Items.Add(choice);
        _formatBox.SelectedIndex = FormatIndex(_working);

        _silenceBox = new NumericUpDown
        {
            Minimum = 0,
            Maximum = 3600,
            Value = Math.Clamp(_working.SilenceAutoStopSeconds, 0, 3600),
            Width = 82,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular),
            TextAlign = HorizontalAlignment.Right,
            AccessibleName = "Stop after silence in seconds",
            Margin = new Padding(0, 0, 8, 0),
        };
        _tips.SetToolTip(_silenceBox, "Automatically stop after this many seconds without sound. 0 disables auto-stop.");
        var silenceHint = new Label
        {
            Text = "seconds without sound   (0 = never)",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            ForeColor = Muted,
            BackColor = Color.White,
            Margin = Padding.Empty,
        };
        var silenceHolder = new TableLayoutPanel
        {
            ColumnCount = 2,
            RowCount = 1,
            Height = 32,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            BackColor = Color.White,
        };
        silenceHolder.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        silenceHolder.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        silenceHolder.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        silenceHolder.Controls.Add(_silenceBox, 0, 0);
        silenceHolder.Controls.Add(silenceHint, 1, 0);

        var audioTable = NewTable();
        AddRow(audioTable, "Audio source", deviceHolder);
        AddRow(audioTable, "Format", _formatBox);
        AddRow(audioTable, "Stop after silence", silenceHolder, last: true);
        AddNote(audioTable, "Auto-stop discards a take only when no sound was heard at all. Audio changes apply to new recordings.");
        AddNote(audioTable, "MP3 is encoded after stopping with Windows' built-in encoder; surround output is downmixed to stereo.");
        _cards.Controls.Add(new SectionPanel("Audio", audioTable));

        // ── Behaviour card ───────────────────────────────────────────────────
        _notifyCheck = MakeCheckBox("Show a notification when recording starts or stops", _working.NotifyOnStateChange);
        _barCheck = MakeCheckBox("Show the small recording bar while recording", _working.ShowRecordingBar);
        _autoStartCheck = MakeCheckBox("Start recording when the app launches", _working.StartRecordingOnLaunch);
        _startWithWindowsCheck = MakeCheckBox("Start Tray Audio Recorder with Windows (in the tray)", _working.StartWithWindows);
        _checkTips.SetToolTip(_startWithWindowsCheck, "Adds a current-user startup entry. No administrator rights are needed.");

        var behaviourTable = NewTable();
        AddCheckRow(behaviourTable, _notifyCheck);
        AddCheckRow(behaviourTable, _barCheck);
        AddCheckRow(behaviourTable, _autoStartCheck);
        AddCheckRow(behaviourTable, _startWithWindowsCheck, last: true);
        _cards.Controls.Add(new SectionPanel("Behaviour", behaviourTable));

        // ── Footer ───────────────────────────────────────────────────────────
        _footer = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(248, 250, 252), Margin = Padding.Empty };
        _footer.Paint += (_, e) =>
        {
            using var pen = new Pen(Line);
            e.Graphics.DrawLine(pen, 0, 0, _footer.Width, 0);
        };
        _openFolderButton = MakeFooterButton("Open recordings folder", primary: false);
        _cancelButton = MakeFooterButton("Cancel", primary: false);
        _saveButton = MakeFooterButton("Save", primary: true);
        _saveButton.AccessibleName = "Save settings";
        _openFolderButton.Click += (_, _) => OpenRecordingsFolderFromForm();
        _cancelButton.Click += (_, _) => Close();
        _saveButton.Click += (_, _) => SaveClicked();
        _footer.Controls.Add(_openFolderButton);
        _footer.Controls.Add(_cancelButton);
        _footer.Controls.Add(_saveButton);
        _footer.Resize += (_, _) => LayoutFooter();
        _footer.Height = 62;

        // ── Root layout ──────────────────────────────────────────────────────
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            BackColor = Canvas,
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 78f));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 62f));
        root.Controls.Add(header, 0, 0);
        root.Controls.Add(_cardsPanel, 0, 1);
        root.Controls.Add(_footer, 0, 2);
        Controls.Add(root);

        LoadDeviceChoices(_working.AudioDeviceId);

        AcceptButton = _saveButton;
        CancelButton = _cancelButton;

        _statusTimer = new System.Windows.Forms.Timer { Interval = 300 };
        _statusTimer.Tick += (_, _) => RefreshStatus();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
        if (Height > area.Height - 12)
        {
            Height = Math.Max(460, area.Height - 12);
            Left = area.Left + Math.Max(0, (area.Width - Width) / 2);
            Top = area.Top + Math.Max(0, (area.Height - Height) / 2);
        }
        RefreshLayout();
        _statusTimer.Start();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        // Size the window so every card is visible when the screen has room; smaller screens get a
        // scrollbar instead. This runs before the window is first shown.
        PerformLayout();
        LayoutCards();
        const int headerHeight = 78;
        const int footerHeight = 62;
        int wantedClientHeight = headerHeight + _cards.Bottom + 14 + footerHeight;
        Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
        int chrome = Math.Max(0, Height - ClientSize.Height);
        int maxClientHeight = Math.Max(420, area.Height - chrome - 16);
        int targetHeight = Math.Clamp(wantedClientHeight, 420, maxClientHeight);
        if (ClientSize.Height != targetHeight)
            ClientSize = new Size(ClientSize.Width, targetHeight);
        Left = area.Left + Math.Max(0, (area.Width - Width) / 2);
        Top = area.Top + Math.Max(0, (area.Height - Height) / 2);
    }

    /// <summary>Recomputes card heights and status; also used to render the window off-screen in tests.</summary>
    internal void RefreshLayout()
    {
        LayoutCards();
        LayoutFooter();
        RefreshStatus();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _statusTimer.Stop();
        base.OnFormClosed(e);
    }

    private static int FormatIndex(AppSettings settings)
    {
        for (int i = 0; i < formatChoices.Length; i++)
        {
            FormatChoice choice = formatChoices[i];
            if (choice.FileFormat != settings.OutputFormat) continue;
            if (choice.FileFormat == RecordingFileFormat.Wav && choice.WavEncoding == settings.WavEncoding) return i;
            if (choice.FileFormat == RecordingFileFormat.Mp3 && choice.Mp3BitrateKbps == settings.Mp3BitrateKbps) return i;
        }
        return 0;
    }

    // Kept in sync with the items added to _formatBox in the constructor.
    private static readonly FormatChoice[] formatChoices =
    {
        new(RecordingFileFormat.Wav, WavEncoding.Pcm16, 0, "WAV · 16-bit PCM (recommended)"),
        new(RecordingFileFormat.Wav, WavEncoding.Pcm24, 0, "WAV · 24-bit PCM"),
        new(RecordingFileFormat.Wav, WavEncoding.Float32, 0, "WAV · 32-bit float"),
        new(RecordingFileFormat.Mp3, WavEncoding.Pcm16, 128, "MP3 · 128 kbps"),
        new(RecordingFileFormat.Mp3, WavEncoding.Pcm16, 192, "MP3 · 192 kbps (recommended)"),
        new(RecordingFileFormat.Mp3, WavEncoding.Pcm16, 256, "MP3 · 256 kbps"),
        new(RecordingFileFormat.Mp3, WavEncoding.Pcm16, 320, "MP3 · 320 kbps"),
    };

    // ── Table construction helpers ───────────────────────────────────────────

    private static TableLayoutPanel NewTable()
    {
        var table = new TableLayoutPanel
        {
            AutoSize = false,
            ColumnCount = 2,
            RowCount = 0,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            BackColor = Color.White,
            Dock = DockStyle.None,
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 190f));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        return table;
    }

    private static void AddRow(TableLayoutPanel table, string label, Control control, bool last = false)
    {
        int row = table.RowCount++;
        int bottom = last ? 0 : 8;
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var caption = new Label
        {
            Text = label,
            AutoSize = false,
            Height = 32,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Muted,
            BackColor = Color.White,
            Margin = new Padding(0, 0, 12, bottom),
            UseMnemonic = false,
        };
        control.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        control.Margin = new Padding(0, 0, 0, bottom);
        table.Controls.Add(caption, 0, row);
        table.Controls.Add(control, 1, row);
    }

    private static void AddNote(TableLayoutPanel table, string text)
    {
        int row = table.RowCount++;
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var note = new Label
        {
            Text = text,
            AutoSize = true,
            Font = new Font("Segoe UI", 8.5f, FontStyle.Regular),
            ForeColor = Subtle,
            BackColor = Color.White,
            Margin = new Padding(0, 4, 0, 0),
            UseMnemonic = false,
        };
        table.Controls.Add(note, 0, row);
        table.SetColumnSpan(note, 2);
    }

    private static void AddCheckRow(TableLayoutPanel table, CheckBox check, bool last = false)
    {
        int row = table.RowCount++;
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        check.Margin = new Padding(0, 0, 0, last ? 0 : 5);
        table.Controls.Add(check, 0, row);
        table.SetColumnSpan(check, 2);
    }

    private static TableLayoutPanel MakeInlineHolder(Control main, Control side, int height)
    {
        var holder = new TableLayoutPanel
        {
            ColumnCount = 2,
            RowCount = 1,
            AutoSize = false,
            Height = height,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            BackColor = Color.White,
        };
        holder.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        holder.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        holder.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        main.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        main.Margin = new Padding(0, 0, 8, 0);
        side.Anchor = AnchorStyles.Right;
        side.Margin = Padding.Empty;
        holder.Controls.Add(main, 0, 0);
        holder.Controls.Add(side, 1, 0);
        return holder;
    }

    private static CheckBox MakeCheckBox(string text, bool isChecked)
    {
        return new CheckBox
        {
            Text = text,
            Checked = isChecked,
            AutoSize = true,
            ForeColor = Ink,
            BackColor = Color.White,
            FlatStyle = FlatStyle.System,
            UseMnemonic = false,
            Cursor = Cursors.Hand,
        };
    }

    private static Button MakeRowButton(string text)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.White,
            ForeColor = Ink,
            Font = new Font("Segoe UI", 9f, FontStyle.Regular),
            Cursor = Cursors.Hand,
            UseVisualStyleBackColor = false,
            Padding = new Padding(10, 4, 10, 4),
            Margin = Padding.Empty,
            TabStop = true,
        };
        button.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
        button.FlatAppearance.BorderSize = 1;
        button.FlatAppearance.MouseOverBackColor = Color.FromArgb(241, 245, 249);
        button.FlatAppearance.MouseDownBackColor = Color.FromArgb(226, 232, 240);
        return button;
    }

    private static Button MakeFooterButton(string text, bool primary)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Color.FromArgb(37, 99, 235) : Color.White,
            ForeColor = primary ? Color.White : Ink,
            Font = new Font("Segoe UI", 9.5f, primary ? FontStyle.Bold : FontStyle.Regular),
            Cursor = Cursors.Hand,
            UseVisualStyleBackColor = false,
            Padding = new Padding(14, 6, 14, 6),
            Margin = Padding.Empty,
            TabStop = true,
        };
        button.FlatAppearance.BorderSize = primary ? 0 : 1;
        button.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
        button.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(29, 78, 216) : Color.FromArgb(241, 245, 249);
        button.FlatAppearance.MouseDownBackColor = primary ? Color.FromArgb(30, 64, 175) : Color.FromArgb(226, 232, 240);
        return button;
    }

    // ── Layout ───────────────────────────────────────────────────────────────

    private void LayoutCards()
    {
        if (_cardsPanel.ClientSize.Width <= 0) return;
        int width = Math.Max(420, _cardsPanel.ClientSize.Width - 40 - 20);
        int y = 0;
        _cards.SuspendLayout();
        try
        {
            foreach (Control card in _cards.Controls)
            {
                card.Width = width;
                card.PerformLayout();
                card.Location = new Point(0, y);
                y += card.Height + card.Margin.Bottom;
            }
            _cards.Location = new Point(20, 14);
            _cards.Size = new Size(width, Math.Max(1, y - 12));
            _cardsPanel.AutoScrollMinSize = new Size(0, y + 2);
        }
        finally
        {
            _cards.ResumeLayout(true);
        }
    }

    private void LayoutFooter()
    {
        if (_saveButton is null) return;
        int y1 = Math.Max(0, (_footer.ClientSize.Height - _saveButton.Height) / 2);
        _saveButton.Location = new Point(
            _footer.ClientSize.Width - 22 - _saveButton.Width,
            y1);
        _cancelButton.Location = new Point(
            _saveButton.Left - 10 - _cancelButton.Width,
            Math.Max(0, (_footer.ClientSize.Height - _cancelButton.Height) / 2));
        _openFolderButton.Location = new Point(
            22,
            Math.Max(0, (_footer.ClientSize.Height - _openFolderButton.Height) / 2));
    }

    private void RefreshStatus()
    {
        RecorderState state = _engine.State;
        if (state == RecorderState.Idle)
        {
            _statusLabel.Text = "●  Ready";
            _statusLabel.ForeColor = Subtle;
        }
        else if (state == RecorderState.Encoding)
        {
            _statusLabel.Text = "●  Saving MP3…";
            _statusLabel.ForeColor = Color.FromArgb(109, 40, 217);
        }
        else
        {
            _statusLabel.Text = $"●  {(state == RecorderState.Paused ? "Paused" : "Recording")} {UiFormat.Duration(_engine.RecordedDuration)}";
            _statusLabel.ForeColor = state == RecorderState.Paused
                ? Color.FromArgb(180, 83, 9)
                : Color.FromArgb(185, 28, 28);
        }
        _statusLabel.Left = Math.Max(74, _statusLabel.Parent!.ClientSize.Width - _statusLabel.Width - 24);
    }

    // ── Device list ──────────────────────────────────────────────────────────

    private void LoadDeviceChoices(string? selectedId)
    {
        selectedId ??= _working.AudioDeviceId;
        var choices = new List<DeviceChoice>
        {
            new("", "", "Default output device (Windows default)"),
        };

        foreach (AudioDeviceInfo device in AudioDeviceCatalog.GetOutputDevices())
        {
            string display = device.Name + (device.IsDefault ? "  — current default" : "");
            choices.Add(new DeviceChoice(device.Id, device.Name, display));
        }

        if (!string.IsNullOrEmpty(selectedId) && choices.All(c => c.Id != selectedId))
        {
            string savedName = selectedId == _working.AudioDeviceId && !string.IsNullOrWhiteSpace(_working.AudioDeviceName)
                ? _working.AudioDeviceName
                : "Previously selected device";
            choices.Add(new DeviceChoice(selectedId, savedName, savedName + "  — not available"));
        }

        _deviceBox.BeginUpdate();
        try
        {
            _deviceBox.Items.Clear();
            foreach (DeviceChoice choice in choices) _deviceBox.Items.Add(choice);
            int index = choices.FindIndex(c => c.Id == selectedId);
            _deviceBox.SelectedIndex = index >= 0 ? index : 0;
        }
        finally
        {
            _deviceBox.EndUpdate();
        }
    }

    // ── Button handlers ──────────────────────────────────────────────────────

    private void BrowseForFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Choose where recordings are saved",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };
        string current = _outputDirBox.Text.Trim();
        if (current.Length > 0 && Directory.Exists(current)) dialog.SelectedPath = current;
        if (dialog.ShowDialog(this) == DialogResult.OK) _outputDirBox.Text = dialog.SelectedPath;
    }

    private void OpenRecordingsFolderFromForm()
    {
        try
        {
            string input = Environment.ExpandEnvironmentVariables(_outputDirBox.Text.Trim());
            if (input.Length == 0) throw new InvalidOperationException("Choose an output folder first.");
            string full = Path.GetFullPath(input);
            Directory.CreateDirectory(full);
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{full}\"", UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Could not open the folder", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>Reads the controls into a settings object. Does not validate or persist it.</summary>
    internal AppSettings CollectSettings()
    {
        var candidate = _working.Clone();
        candidate.OutputDirectory = _outputDirBox.Text.Trim();
        candidate.FileNamePrefix = _prefixBox.Text.Trim();
        candidate.StartStopHotkey = _startStopBox.Value;
        candidate.PauseResumeHotkey = _pauseBox.Value;
        candidate.OpenSettingsHotkey = _settingsBox.Value;
        if (_deviceBox.SelectedItem is DeviceChoice device)
        {
            candidate.AudioDeviceId = device.Id;
            candidate.AudioDeviceName = device.Id.Length == 0 ? "" : device.RawName;
        }
        else
        {
            candidate.AudioDeviceId = "";
            candidate.AudioDeviceName = "";
        }
        if (_formatBox.SelectedItem is FormatChoice format)
        {
            candidate.OutputFormat = format.FileFormat;
            if (format.FileFormat == RecordingFileFormat.Wav)
                candidate.WavEncoding = format.WavEncoding;
            else
                candidate.Mp3BitrateKbps = format.Mp3BitrateKbps;
        }
        else
        {
            candidate.OutputFormat = RecordingFileFormat.Wav;
            candidate.WavEncoding = WavEncoding.Pcm16;
        }
        candidate.SilenceAutoStopSeconds = (int)_silenceBox.Value;
        candidate.NotifyOnStateChange = _notifyCheck.Checked;
        candidate.ShowRecordingBar = _barCheck.Checked;
        candidate.StartRecordingOnLaunch = _autoStartCheck.Checked;
        candidate.StartWithWindows = _startWithWindowsCheck.Checked;
        return candidate;
    }

    private void SaveClicked()
    {
        if (!_app.TrySaveSettings(CollectSettings(), out _, out List<string> errors))
        {
            MessageBox.Show(
                this,
                string.Join(Environment.NewLine + Environment.NewLine, errors),
                "Settings not saved",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _statusTimer?.Dispose();
            _tips?.Dispose();
            _checkTips?.Dispose();
        }
        base.Dispose(disposing);
        if (disposing)
        {
            _formIcon?.Dispose();
        }
    }
}
