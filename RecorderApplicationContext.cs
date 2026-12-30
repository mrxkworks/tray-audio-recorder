using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows.Forms;

namespace TrayAudioRecorder;

/// <summary>
/// Owns the tray icon, context menu, recorder engine and windows. The app starts with no visible
/// window; a left click on the tray icon opens Settings and right click opens the menu.
/// </summary>
internal sealed class RecorderApplicationContext : ApplicationContext
{
    private readonly SettingsStore _store;
    private readonly AudioRecorderEngine _engine;
    private readonly HotkeyManager _hotkeys;
    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _toggleItem;
    private readonly ToolStripMenuItem _pauseItem;
    private readonly ToolStripMenuItem _settingsItem;
    private readonly ToolStripMenuItem _openFolderItem;
    private readonly ToolStripMenuItem _exitItem;
    private readonly Dictionary<RecorderState, Icon> _icons = new();
    private readonly ConcurrentQueue<Action> _uiQueue = new();
    private readonly System.Windows.Forms.Timer _queueTimer;
    private readonly System.Windows.Forms.Timer _trayTimer;
    private readonly System.Windows.Forms.Timer _startupTimer;
    private readonly EventWaitHandle _showSettingsSignal;
    private AppSettings _settings;
    private SettingsForm? _settingsForm;
    private RecordingBarForm? _bar;
    private string? _startupWarning;
    private bool _firstRun;
    private bool _exiting;
    private bool _cleanedUp;
    private RecorderState _shownTrayState = RecorderState.Idle;
    private bool _trayIconInitialized;

    public RecorderApplicationContext(string[] args, EventWaitHandle showSettingsSignal)
    {
        _showSettingsSignal = showSettingsSignal;
        _store = new SettingsStore();
        _firstRun = !_store.SettingsFileExists;
        _settings = _store.Load(out string? loadWarning);
        if (!string.IsNullOrEmpty(loadWarning)) _startupWarning = loadWarning;

        _engine = new AudioRecorderEngine();
        _engine.RecordingStopped += OnEngineRecordingStopped;
        _hotkeys = new HotkeyManager();
        _hotkeys.Pressed += OnHotkeyPressed;

        foreach (RecorderState state in Enum.GetValues<RecorderState>())
            _icons[state] = TrayIconFactory.Create(state);

        _toggleItem = new ToolStripMenuItem("Start recording", null, (_, _) => ToggleRecording());
        _pauseItem = new ToolStripMenuItem("Pause recording", null, (_, _) => TogglePause());
        _settingsItem = new ToolStripMenuItem("Settings…", null, (_, _) => ShowSettings());
        _openFolderItem = new ToolStripMenuItem("Open recordings folder", null, (_, _) => OpenRecordingsFolder());
        _exitItem = new ToolStripMenuItem("Exit", null, (_, _) => ExitApplication());
        _toggleItem.Font = new Font(_toggleItem.Font, FontStyle.Bold);

        _menu = new ContextMenuStrip();
        _menu.Items.AddRange(new ToolStripItem[]
        {
            _toggleItem,
            _pauseItem,
            new ToolStripSeparator(),
            _settingsItem,
            _openFolderItem,
            new ToolStripSeparator(),
            _exitItem,
        });

        _tray = new NotifyIcon
        {
            Icon = _icons[RecorderState.Idle],
            Text = "Tray Audio Recorder — Ready",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ShowSettings();
        };

        _queueTimer = new System.Windows.Forms.Timer { Interval = 50 };
        _queueTimer.Tick += (_, _) => DrainQueue();
        _queueTimer.Start();

        _trayTimer = new System.Windows.Forms.Timer { Interval = 500 };
        _trayTimer.Tick += (_, _) => UpdateTrayUi();
        _trayTimer.Start();

        var errors = _hotkeys.Apply(HotkeyManager.BindingsFor(_settings));
        if (errors.Count > 0)
        {
            string message = string.Join(" ", errors);
            _startupWarning = string.IsNullOrEmpty(_startupWarning) ? message : _startupWarning + "\n" + message;
        }

        StartSignalListener();
        UpdateTrayUi();

        _startupTimer = new System.Windows.Forms.Timer { Interval = 450 };
        _startupTimer.Tick += (_, _) =>
        {
            _startupTimer.Stop();
            OnStartupComplete(args);
        };
        _startupTimer.Start();
    }

    private void OnStartupComplete(string[] args)
    {
        if (_exiting) return;

        if (_firstRun)
        {
            Notify(
                "Tray Audio Recorder is running",
                "Click the tray icon to choose hotkeys, the output folder and audio options. Right-click it to start recording.",
                ToolTipIcon.Info,
                ignoreSetting: true);
        }
        if (!string.IsNullOrEmpty(_startupWarning))
        {
            Notify("Tray Audio Recorder needs attention", _startupWarning!, ToolTipIcon.Warning, ignoreSetting: true);
        }

        if (_settings.StartRecordingOnLaunch && _engine.State == RecorderState.Idle)
            StartRecording();

        if (args.Any(a => string.Equals(a, "--settings", StringComparison.OrdinalIgnoreCase)))
            ShowSettings();
    }

    // ── Tray / menu ──────────────────────────────────────────────────────────

    private void UpdateTrayUi()
    {
        if (_exiting || _cleanedUp) return;
        RecorderState state = _engine.State;
        if (!_trayIconInitialized || state != _shownTrayState)
        {
            _tray.Icon = _icons[state];
            _shownTrayState = state;
            _trayIconInitialized = true;
        }

        string tooltip = state switch
        {
            RecorderState.Recording => "Tray Audio Recorder — Recording " + UiFormat.Duration(_engine.RecordedDuration),
            RecorderState.Paused => "Tray Audio Recorder — Paused",
            RecorderState.Encoding => "Tray Audio Recorder — Saving MP3…",
            _ => "Tray Audio Recorder — Ready",
        };
        if (tooltip.Length > 63) tooltip = tooltip[..63];
        if (_tray.Text != tooltip) _tray.Text = tooltip;

        _toggleItem.Text = state switch
        {
            RecorderState.Idle => "Start recording",
            RecorderState.Encoding => "Saving MP3…",
            _ => "Stop recording",
        };
        _toggleItem.Enabled = state != RecorderState.Encoding;
        _toggleItem.ShortcutKeyDisplayString = ShortcutText(_settings.StartStopHotkey);
        _pauseItem.Text = state == RecorderState.Paused ? "Resume recording" : "Pause recording";
        _pauseItem.Enabled = state is RecorderState.Recording or RecorderState.Paused;
        _pauseItem.ShortcutKeyDisplayString = ShortcutText(_settings.PauseResumeHotkey);
        _settingsItem.ShortcutKeyDisplayString = ShortcutText(_settings.OpenSettingsHotkey);
    }

    private static string ShortcutText(Hotkey hotkey) => hotkey.IsSet ? hotkey.ToString() : "";

    private void Notify(string title, string text, ToolTipIcon icon = ToolTipIcon.Info, bool ignoreSetting = false)
    {
        if (_exiting || _cleanedUp) return;
        if (!ignoreSetting && !_settings.NotifyOnStateChange) return;
        if (string.IsNullOrEmpty(text)) text = title;
        if (text.Length > 240) text = text[..237] + "…";
        try
        {
            _tray.ShowBalloonTip(4500, title, text, icon);
        }
        catch
        {
            // A missing notification area must not hurt recording.
        }
    }

    private void OnHotkeyPressed(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.ToggleRecording:
                ToggleRecording();
                break;
            case HotkeyAction.TogglePause:
                TogglePause();
                break;
            case HotkeyAction.OpenSettings:
                ShowSettings();
                break;
        }
    }

    // ── Recording commands ───────────────────────────────────────────────────

    internal void ToggleRecording()
    {
        if (_exiting) return;
        RecorderState state = _engine.State;
        if (state == RecorderState.Idle) StartRecording();
        else if (state is RecorderState.Recording or RecorderState.Paused) StopRecording();
    }

    internal void StartRecording()
    {
        if (_exiting || _engine.State != RecorderState.Idle) return;
        try
        {
            _engine.Start(_settings);
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, _store.ConfigDirectory);
            string message = ex is RecorderException ? ex.Message : "Unexpected error: " + ex.Message;
            UpdateTrayUi();
            Notify("Could not start recording", message, ToolTipIcon.Error, ignoreSetting: true);
            return;
        }

        UpdateTrayUi();
        if (_settings.ShowRecordingBar)
        {
            EnsureBar();
            _bar!.ShowForRecording();
        }

        string howToStop = _settings.StartStopHotkey.IsSet
            ? $"Press {_settings.StartStopHotkey} again or use the tray icon to stop."
            : "Use the tray icon to stop or pause.";
        Notify("Recording started", howToStop);
    }

    internal void StopRecording()
    {
        if (_engine.State == RecorderState.Idle) return;
        _engine.Stop();
    }

    internal void TogglePause()
    {
        RecorderState state = _engine.State;
        if (state == RecorderState.Recording) _engine.Pause();
        else if (state == RecorderState.Paused) _engine.Resume();
        else return;
        UpdateTrayUi();
    }

    private void EnsureBar()
    {
        if (_bar != null && !_bar.IsDisposed) return;
        _bar = new RecordingBarForm(
            _engine,
            TogglePause,
            StopRecording,
            ShortcutText(_settings.PauseResumeHotkey),
            ShortcutText(_settings.StartStopHotkey));
    }

    private void RecreateBarForSettings()
    {
        if (_bar != null)
        {
            RecordingBarForm old = _bar;
            _bar = null;
            try { if (!old.IsDisposed) old.Close(); } catch { /* ignore */ }
        }
        if ((_engine.State is RecorderState.Recording or RecorderState.Paused) && _settings.ShowRecordingBar)
        {
            EnsureBar();
            _bar!.ShowForRecording();
        }
    }

    private void OnEngineRecordingStopped(object? sender, RecordingStoppedEventArgs e)
    {
        // Called on a capture/timer thread. Marshal to the UI through our queue.
        _uiQueue.Enqueue(() => HandleRecordingStopped(e));
    }

    private void HandleRecordingStopped(RecordingStoppedEventArgs e)
    {
        if (_exiting) return;
        if (_bar != null && !_bar.IsDisposed) _bar.HideBar();
        UpdateTrayUi();

        if (e.Error != null)
        {
            string message = e.Error.Message;
            message += e.FilePath is not null
                ? "\nSaved the captured audio to " + e.FilePath
                : "\nNothing was saved.";
            Notify("Recording problem", message, ToolTipIcon.Error, ignoreSetting: true);
        }
        else if (e.DiscardedForSilence)
        {
            Notify(
                "No sound was detected",
                $"Nothing was saved: the output was silent for {e.SilenceTimeoutSeconds} s, so auto-stop ended the recording.",
                ToolTipIcon.Info,
                ignoreSetting: true);
        }
        else if (e.FilePath is not null)
        {
            Notify(
                "Recording saved",
                $"{Path.GetFileName(e.FilePath)}  ·  {UiFormat.Duration(e.Duration)}",
                ToolTipIcon.Info);
        }
    }

    // ── Settings ─────────────────────────────────────────────────────────────

    internal void ShowSettings()
    {
        if (_exiting) return;
        if (_settingsForm != null && !_settingsForm.IsDisposed)
        {
            if (_settingsForm.WindowState == FormWindowState.Minimized)
                _settingsForm.WindowState = FormWindowState.Normal;
            _settingsForm.Show();
            _settingsForm.Activate();
            _settingsForm.BringToFront();
            return;
        }

        var form = PrepareSettingsForm();
        form.Show();
        form.Activate();
    }

    /// <summary>
    /// Creates the settings window and suspends the global hotkeys. While Settings is open its
    /// shortcut boxes must receive key presses that would otherwise trigger those hotkeys.
    /// The caller shows the form; tests also use this to render/drive it off-screen.
    /// </summary>
    internal SettingsForm PrepareSettingsForm()
    {
        _hotkeys.UnregisterAll();
        var form = new SettingsForm(this, _settings, _engine);
        _settingsForm = form;
        form.FormClosed += (_, _) => OnSettingsFormClosed(form);
        return form;
    }

    private void OnSettingsFormClosed(SettingsForm form)
    {
        if (ReferenceEquals(_settingsForm, form)) _settingsForm = null;
        if (_exiting || _cleanedUp) return;
        if (!_hotkeys.IsActive)
        {
            var errors = _hotkeys.Apply(HotkeyManager.BindingsFor(_settings));
            if (errors.Count > 0)
                Notify("Some shortcuts are unavailable", string.Join(" ", errors), ToolTipIcon.Warning, ignoreSetting: true);
        }
        UpdateTrayUi();
    }

    /// <summary>
    /// Validates and persists settings, updating the Windows startup entry and global hotkeys.
    /// Called by the settings form before it closes. On failure nothing is changed.
    /// </summary>
    internal bool TrySaveSettings(AppSettings candidate, out AppSettings normalized, out List<string> errors)
    {
        normalized = candidate;
        if (!SettingsValidator.TryNormalizeForSave(candidate, out AppSettings clean, out errors))
            return false;

        AppSettings previous = _settings;
        try
        {
            StartupManager.SetEnabled(clean.StartWithWindows);
        }
        catch (Exception ex)
        {
            errors.Add("Could not update \"Start with Windows\": " + ex.Message);
            return false;
        }

        var hotkeyErrors = _hotkeys.Apply(HotkeyManager.BindingsFor(clean));
        if (hotkeyErrors.Count > 0)
        {
            try { StartupManager.SetEnabled(previous.StartWithWindows); } catch { /* best effort */ }
            errors.AddRange(hotkeyErrors);
            return false;
        }

        try
        {
            _store.Save(clean);
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, _store.ConfigDirectory);
            errors.Add("Could not save the settings file: " + ex.Message);
            try { StartupManager.SetEnabled(previous.StartWithWindows); } catch { /* best effort */ }
            if (_settingsForm is { IsDisposed: false, Visible: true })
                _hotkeys.UnregisterAll(); // Keep shortcuts suspended while Settings stays open.
            else
                _hotkeys.Apply(HotkeyManager.BindingsFor(previous));
            return false;
        }

        _settings = clean;
        RecreateBarForSettings();
        UpdateTrayUi();
        normalized = clean;
        return true;
    }

    private void OpenRecordingsFolder()
    {
        try
        {
            string full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(_settings.OutputDirectory));
            Directory.CreateDirectory(full);
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{full}\"", UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Notify("Could not open the recordings folder", ex.Message, ToolTipIcon.Error, ignoreSetting: true);
        }
    }

    // ── Shutdown ─────────────────────────────────────────────────────────────

    internal void ExitApplication()
    {
        if (_exiting) return;
        if (_engine.State == RecorderState.Encoding)
        {
            MessageBox.Show(
                "The recording is still being saved as MP3.\n\nWait for the \"Recording saved\" notification, then exit again.",
                "Tray Audio Recorder",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }
        if (_engine.State != RecorderState.Idle)
        {
            DialogResult result = MessageBox.Show(
                "A recording is in progress.\n\nStop recording, save the file and exit?",
                "Tray Audio Recorder",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2);
            if (result != DialogResult.Yes) return;

            _exiting = true;
            _engine.Stop();
            bool idle = _engine.WaitForIdle(TimeSpan.FromSeconds(10));
            if (!idle)
            {
                _exiting = false;
                Notify(
                    "The recording could not be stopped",
                    "It did not finish in time. Try stopping it from the bar, then exit again.",
                    ToolTipIcon.Error,
                    ignoreSetting: true);
                return;
            }
        }

        _exiting = true;
        ExitThread();
    }

    protected override void ExitThreadCore()
    {
        Cleanup();
        base.ExitThreadCore();
    }

    private void Cleanup()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        _exiting = true;

        try { _startupTimer.Stop(); } catch { /* ignore */ }
        _queueTimer.Stop();
        _trayTimer.Stop();

        if (_settingsForm != null && !_settingsForm.IsDisposed)
        {
            try { _settingsForm.Close(); } catch { /* ignore */ }
        }
        if (_bar != null && !_bar.IsDisposed)
        {
            try { _bar.Close(); } catch { /* ignore */ }
        }

        _tray.Visible = false;
        _tray.Dispose();
        _menu.Dispose();
        foreach (Icon icon in _icons.Values)
        {
            try { icon.Dispose(); } catch { /* ignore */ }
        }
        _icons.Clear();

        _hotkeys.Pressed -= OnHotkeyPressed;
        _hotkeys.Dispose();
        _engine.RecordingStopped -= OnEngineRecordingStopped;
        _engine.Dispose();

        _queueTimer.Dispose();
        _trayTimer.Dispose();
        _startupTimer.Dispose();
    }

    // ── Single-instance signal / UI dispatch ─────────────────────────────────

    // Read-only views used by the smoke-test harness.
    internal RecorderState State => _engine.State;
    internal AudioRecorderEngine Engine => _engine;
    internal RecordingBarForm? Bar => _bar;
    internal SettingsForm? SettingsWindow => _settingsForm;
    internal bool HotkeysActive => _hotkeys.IsActive;
    internal AppSettings CurrentSettings => _settings;

    private void StartSignalListener()
    {
        var thread = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    if (!_showSettingsSignal.WaitOne()) break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (AbandonedMutexException)
                {
                    // Treat as a normal signal.
                }
                if (_exiting) break;
                _uiQueue.Enqueue(ShowSettings);
            }
        })
        {
            IsBackground = true,
            Name = "TrayAudioRecorder.ShowSettingsSignal",
        };
        thread.Start();
    }

    private void DrainQueue()
    {
        while (_uiQueue.TryDequeue(out Action? action))
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                ErrorLog.Write(ex, _store.ConfigDirectory);
            }
        }
    }
}
