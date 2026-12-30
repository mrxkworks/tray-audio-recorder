using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using NAudio.Wave;
using TrayAudioRecorder;

namespace RecorderSmoke;

/// <summary>
/// In-process UI/integration smoke test. It runs the real application context and real global
/// hotkeys, but keeps all forms off-screen so it does not take over the desktop: the tray-only run
/// has no visible windows, and the settings/bar windows are rendered with DrawToBitmap.
/// </summary>
internal static class UiSmoke
{
    private static int _passed;
    private static int _failed;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    public static int Run(string[] args)
    {
        string root = Path.Combine(Path.GetTempPath(), "TrayAudioRecorderUiSmoke-" + Guid.NewGuid().ToString("N"));
        string configDir = Path.Combine(root, "config");
        string outDir = Path.Combine(root, "recordings");
        string editedOutDir = Path.Combine(root, "edited-recordings");
        string shotsDir = args.Length > 1 && !string.IsNullOrWhiteSpace(args[1])
            ? Path.GetFullPath(args[1])
            : Path.Combine(root, "screenshots");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(shotsDir);

        string? previousConfigOverride = Environment.GetEnvironmentVariable("TRAY_AUDIO_RECORDER_CONFIG_DIR");
        Environment.SetEnvironmentVariable("TRAY_AUDIO_RECORDER_CONFIG_DIR", configDir);

        try
        {
            string tonePath = Path.Combine(root, "ui-tone.wav");
            WriteTone(tonePath, seconds: 3.0, frequency: 523.25);

            var initial = new AppSettings
            {
                OutputDirectory = outDir,
                FileNamePrefix = "ui_smoke",
                NotifyOnStateChange = false,
                ShowRecordingBar = false, // keeps the live tray-only run free of on-screen windows
                StartRecordingOnLaunch = false,
                StartWithWindows = false,
                WavEncoding = WavEncoding.Pcm16,
                AudioDeviceId = "",
                SilenceAutoStopSeconds = 0,
            };
            initial.StartStopHotkey = Hotkey.Of(true, true, true, Keys.F9);
            initial.PauseResumeHotkey = Hotkey.Of(true, true, true, Keys.F10);
            initial.OpenSettingsHotkey = Hotkey.Of(true, true, true, Keys.F11);

            var store = new SettingsStore(configDir);
            store.Save(initial);

            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            using var signal = new EventWaitHandle(
                false,
                EventResetMode.AutoReset,
                "Local\\TrayAudioRecorderUiSmoke-" + Guid.NewGuid().ToString("N"));
            var context = new RecorderApplicationContext(new[] { "--tray" }, signal);
            var timer = new System.Windows.Forms.Timer { Interval = 700 };
            timer.Tick += async (_, _) =>
            {
                timer.Stop();
                try
                {
                    await DriveAsync(context, outDir, editedOutDir, configDir, shotsDir, tonePath);
                }
                catch (Exception ex)
                {
                    _failed++;
                    Console.WriteLine("UI smoke driver threw: " + ex);
                }
                finally
                {
                    try { timer.Dispose(); } catch { /* ignore */ }
                    if (context.State != RecorderState.Idle)
                    {
                        try { context.StopRecording(); } catch { /* ignore */ }
                        for (int i = 0; i < 100 && context.State != RecorderState.Idle; i++) await Task.Delay(50);
                    }
                    if (context.State == RecorderState.Idle)
                    {
                        context.ExitApplication();
                    }
                    else
                    {
                        Console.WriteLine("FAIL: recorder did not return to Idle; aborting the UI harness process.");
                        Environment.Exit(3);
                    }
                }
            };
            timer.Start();
            Application.Run(context);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TRAY_AUDIO_RECORDER_CONFIG_DIR", previousConfigOverride);
            try { Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }

        Console.WriteLine($"\n{_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task DriveAsync(
        RecorderApplicationContext context,
        string outDir,
        string editedOutDir,
        string configDir,
        string shotsDir,
        string tonePath)
    {
        Console.WriteLine("== Tray-only startup ==");
        await Task.Delay(80);
        Check(Application.OpenForms.Count == 0, "no windows are visible on startup (tray-only)");
        Check(context.State == RecorderState.Idle, "recorder starts idle");
        Check(context.HotkeysActive, "configured global hotkeys are active");

        Console.WriteLine("\n== Hotkey start / tone capture / bar render ==");
        TapHotkey(Keys.F9);
        Check(await WaitUntil(() => context.State == RecorderState.Recording, 3000), "Ctrl+Alt+Shift+F9 starts recording");
        Check(context.Bar is null, "recording bar stays hidden when its setting is off");

        WaveOutEvent? output = null;
        WaveFileReader? reader = null;
        try
        {
            reader = new WaveFileReader(tonePath);
            output = new WaveOutEvent();
            output.Init(reader);
            output.Play();
            await Task.Delay(500);
            Check(output.PlaybackState == PlaybackState.Playing, "test tone is playing through the default output");

            // Render the real recording bar off-screen while a recording is in progress.
            using (var bar = new RecordingBarForm(
                       context.Engine,
                       () => { },
                       () => { },
                       "Ctrl + Alt + Shift + F10",
                       "Ctrl + Alt + Shift + F9"))
            {
                // Show it off-screen without activation: WinForms only paints child controls of
                // visible forms, and DrawToBitmap needs them painted.
                bar.StartPosition = FormStartPosition.Manual;
                bar.Location = new Point(-30000, -30000);
                bar.Show();
                await Task.Delay(120);
                bar.RefreshDisplay();
                await Task.Delay(560);
                bar.RefreshDisplay();
                var labelTexts = Descendants<Label>(bar).Select(l => l.Text).ToList();
                Check(labelTexts.Contains("Recording"), "bar shows Recording");
                Check(Descendants<Button>(bar).Any(b => b.Text == "Pause") && Descendants<Button>(bar).Any(b => b.Text == "Stop"),
                    "bar has Pause and Stop buttons");
                Check(Descendants<LevelMeter>(bar).Any(), "bar has a level meter");
                RenderForm(bar, Path.Combine(shotsDir, "recording-bar.png"));
                bar.Close();
            }

            Console.WriteLine("\n== Pause / resume through hotkey ==");
            TapHotkey(Keys.F10);
            await Task.Delay(200);
            Check(context.State == RecorderState.Paused, "Ctrl+Alt+Shift+F10 pauses recording");
            await Task.Delay(350);
            TapHotkey(Keys.F10);
            await Task.Delay(200);
            Check(context.State == RecorderState.Recording, "Ctrl+Alt+Shift+F10 resumes recording");

            var wait = Stopwatch.StartNew();
            while (output.PlaybackState == PlaybackState.Playing && wait.Elapsed < TimeSpan.FromSeconds(12))
                await Task.Delay(30);
        }
        finally
        {
            try { output?.Stop(); } catch { /* ignore */ }
            try { output?.Dispose(); } catch { /* ignore */ }
            try { reader?.Dispose(); } catch { /* ignore */ }
        }
        await Task.Delay(300);
        TapHotkey(Keys.F9);
        Check(await WaitUntil(() => context.State == RecorderState.Idle, 6000), "Ctrl+Alt+Shift+F9 stops recording and returns to Idle");
        Check(Application.OpenForms.Count == 0, "tray-only run still has no visible windows");

        string[] hotkeyWavs = Directory.GetFiles(outDir, "*.wav");
        Check(hotkeyWavs.Length == 1, $"hotkey take produced one WAV (found {hotkeyWavs.Length})");
        if (hotkeyWavs.Length > 0)
        {
            using var wav = new WaveFileReader(hotkeyWavs[0]);
            Console.WriteLine($"        {Path.GetFileName(hotkeyWavs[0])}: {wav.TotalTime.TotalSeconds:0.00}s, {wav.WaveFormat.SampleRate} Hz, {wav.WaveFormat.BitsPerSample}-bit, {wav.WaveFormat.Channels} ch");
            Check(wav.TotalTime.TotalSeconds > 1.8, "hotkey take length includes the played audio minus the pause");
            Check(wav.WaveFormat.BitsPerSample == 16 && wav.WaveFormat.Channels >= 1, "hotkey take is a valid 16-bit PCM WAV");
        }

        Console.WriteLine("\n== Settings window: off-screen render ==");
        var previewSettings = new AppSettings
        {
            OutputDirectory = @"C:\Users\You\Music\Tray Audio Recorder",
        };
        using (var preview = new SettingsForm(context, previewSettings, context.Engine))
        {
            // A taller off-screen render shows every card in one image; the real window is 680x740
            // with scrolling, using the same widths and layout code.
            preview.StartPosition = FormStartPosition.Manual;
            preview.Location = new Point(-40000, -40000);
            preview.ShowInTaskbar = false;
            preview.ClientSize = new Size(680, 900);
            preview.Show();
            await Task.Delay(200);
            preview.RefreshLayout();
            var panels = Descendants<SectionPanel>(preview).ToList();
            Check(panels.Count == 4, $"settings has four cards (found {panels.Count})");
            Check(panels.All(p => p.Height > 80), "all cards computed a usable height");
            Check(Descendants<HotkeyBox>(preview).Count() == 3, "three hotkey capture boxes");
            Check(Descendants<CheckBox>(preview).Count() == 4, "four behaviour checkboxes");
            var save = Descendants<Button>(preview).FirstOrDefault(b => b.Text == "Save");
            var cancel = Descendants<Button>(preview).FirstOrDefault(b => b.Text == "Cancel");
            Check(save is not null && cancel is not null, "Save and Cancel buttons exist");
            Check(save is not null && save.Left > cancel!.Left && cancel.Left > 0, "Save is placed to the right of Cancel");
            RenderForm(preview, Path.Combine(shotsDir, "settings.png"));
            preview.Close();
        }

        Console.WriteLine("\n== Settings form: controls, validation and save ==");
        var form = context.PrepareSettingsForm();
        try
        {
            form.StartPosition = FormStartPosition.Manual;
            form.Location = new Point(-40000, -40000);
            form.ShowInTaskbar = false;
            form.Show();
            await Task.Delay(200);
            form.RefreshLayout();
            Check(!context.HotkeysActive, "hotkeys are suspended while the settings form is open");

            var outputBox = Descendants<TextBox>(form).First(t => t.AccessibleName == "Output folder");
            var prefixBox = Descendants<TextBox>(form).First(t => t.AccessibleName == "File name prefix");
            var startBox = Descendants<HotkeyBox>(form).First(h => h.AccessibleName!.Contains("Start or stop"));
            var pauseBox = Descendants<HotkeyBox>(form).First(h => h.AccessibleName!.Contains("Pause or resume"));
            var settingsBox = Descendants<HotkeyBox>(form).First(h => h.AccessibleName!.Contains("Open settings"));
            var formatCombo = Descendants<ComboBox>(form).First(c => c.AccessibleName == "Recording format");
            var deviceCombo = Descendants<ComboBox>(form).First(c => c.AccessibleName == "Audio source");
            var silenceBox = Descendants<NumericUpDown>(form).First(n => n.AccessibleName!.Contains("silence"));
            var barCheck = Descendants<CheckBox>(form).First(c => c.Text.Contains("recording bar"));
            var notifyCheck = Descendants<CheckBox>(form).First(c => c.Text.Contains("notification"));

            Check(outputBox.Text == outDir, "output folder field shows the saved folder");
            Check(prefixBox.Text == "ui_smoke", "prefix field shows the saved prefix");
            Check(startBox.Value.Equals(initialStartHotkey), "start field shows Ctrl + Alt + Shift + F9");
            Check(startBox.Value.ToString() == "Ctrl + Alt + Shift + F9", "hotkey field text is formatted readably");
            Check(deviceCombo.SelectedIndex == 0 && deviceCombo.Items.Count > 1, "default output plus detected devices are listed");
            Check(formatCombo.SelectedIndex == 0 && formatCombo.Items.Count == 7,
                "seven formats are listed with WAV 16-bit selected by default");
            var formats = formatCombo.Items.Cast<FormatChoice>().ToList();
            Check(formats.Take(3).All(f => f.FileFormat == RecordingFileFormat.Wav)
                  && formats.Skip(3).All(f => f.FileFormat == RecordingFileFormat.Mp3)
                  && Mp3Options.BitratesKbps.All(k => formats.Any(f => f.FileFormat == RecordingFileFormat.Mp3 && f.Mp3BitrateKbps == k)),
                "format list has the three WAV variants and MP3 128/192/256/320 kbps");
            Check(!barCheck.Checked && !notifyCheck.Checked, "checkboxes reflect the saved settings");

            // Key capture rules: unmodified keys pass through; Backspace clears; combos are stored.
            Check(!startBox.HandleKeyData(Keys.F9), "an unmodified key is not captured as a shortcut");
            Check(pauseBox.HandleKeyData(Keys.Back) && !pauseBox.Value.IsSet, "Backspace clears a shortcut");
            Check(pauseBox.HandleKeyData(Keys.Control | Keys.Alt | Keys.Shift | Keys.F10)
                  && pauseBox.Value.Equals(Hotkey.Of(true, true, true, Keys.F10)),
                "a new key combination is captured");
            Check(startBox.HandleKeyData(Keys.Control | Keys.Alt | Keys.Shift | Keys.F8)
                  && startBox.Value.Equals(Hotkey.Of(true, true, true, Keys.F8)),
                "start shortcut can be reassigned");

            // Duplicate hotkeys must be rejected, with the old settings and form state intact.
            Check(pauseBox.HandleKeyData(Keys.Control | Keys.Alt | Keys.Shift | Keys.F8), "pause shortcut temporarily duplicates start");
            AppSettings duplicate = form.CollectSettings();
            Check(duplicate.PauseResumeHotkey.Equals(duplicate.StartStopHotkey), "CollectSettings reads the edited hotkey boxes");
            bool savedDuplicate = context.TrySaveSettings(duplicate, out _, out List<string> duplicateErrors);
            Check(!savedDuplicate && duplicateErrors.Any(e => e.Contains("assigned to both", StringComparison.OrdinalIgnoreCase)),
                "duplicate hotkeys are rejected by the save flow");
            Check(context.CurrentSettings.StartStopHotkey.Equals(initialStartHotkey), "a failed save leaves the active settings unchanged");
            Check(!context.HotkeysActive, "hotkeys stay suspended after a failed save while Settings remains open");

            // Correct the duplicate and edit the other fields.
            Check(pauseBox.HandleKeyData(Keys.Control | Keys.Alt | Keys.Shift | Keys.F10), "pause shortcut restored");
            outputBox.Text = editedOutDir;
            prefixBox.Text = "edited";
            int mp3Index = formatCombo.Items.Cast<FormatChoice>().ToList()
                .FindIndex(f => f.FileFormat == RecordingFileFormat.Mp3 && f.Mp3BitrateKbps == 192);
            Check(mp3Index >= 0, "MP3 192 kbps option exists in the format dropdown");
            formatCombo.SelectedIndex = mp3Index;
            silenceBox.Value = 15;
            AppSettings candidate = form.CollectSettings();
            Check(candidate.OutputDirectory == editedOutDir && candidate.FileNamePrefix == "edited"
                  && candidate.OutputFormat == RecordingFileFormat.Mp3 && candidate.Mp3BitrateKbps == 192
                  && candidate.WavEncoding == WavEncoding.Pcm16 && candidate.SilenceAutoStopSeconds == 15
                  && candidate.StartStopHotkey.Equals(Hotkey.Of(true, true, true, Keys.F8))
                  && candidate.PauseResumeHotkey.Equals(Hotkey.Of(true, true, true, Keys.F10))
                  && candidate.OpenSettingsHotkey.Equals(Hotkey.Of(true, true, true, Keys.F11)),
                "form controls are wired to every saved setting");

            bool saved = context.TrySaveSettings(candidate, out AppSettings normalized, out List<string> saveErrors);
            Check(saved, "valid form settings are accepted" + (saveErrors.Count > 0 ? ": " + string.Join("; ", saveErrors) : ""));
            Check(context.CurrentSettings.OutputDirectory == Path.GetFullPath(editedOutDir)
                  && context.CurrentSettings.FileNamePrefix == "edited"
                  && context.CurrentSettings.OutputFormat == RecordingFileFormat.Mp3
                  && context.CurrentSettings.Mp3BitrateKbps == 192
                  && context.CurrentSettings.SilenceAutoStopSeconds == 15
                  && context.CurrentSettings.StartStopHotkey.Equals(Hotkey.Of(true, true, true, Keys.F8)),
                "TrySaveSettings applies the normalized settings in memory");
            Check(Directory.Exists(editedOutDir), "saving creates the new output folder");
            Check(context.HotkeysActive, "hotkeys are re-registered with the new combination");
            Check(File.Exists(new SettingsStore(configDir).SettingsPath), "settings.json exists");
            var onDisk = new SettingsStore(configDir).Load(out string? diskWarning);
            Check(diskWarning is null && onDisk.FileNamePrefix == "edited"
                  && onDisk.OutputFormat == RecordingFileFormat.Mp3 && onDisk.Mp3BitrateKbps == 192
                  && onDisk.SilenceAutoStopSeconds == 15 && onDisk.StartStopHotkey.Equals(Hotkey.Of(true, true, true, Keys.F8))
                  && onDisk.ShowRecordingBar == false && onDisk.NotifyOnStateChange == false,
                "settings.json contains the edited values");
            string diskJson = File.ReadAllText(new SettingsStore(configDir).SettingsPath);
            Check(diskJson.Contains("\"Mp3\"", StringComparison.Ordinal) && diskJson.Contains("\"Mp3BitrateKbps\": 192", StringComparison.Ordinal),
                "settings.json stores MP3 and its bitrate");
        }
        finally
        {
            if (!form.IsDisposed)
            {
                form.Close();
                form.Dispose();
            }
        }

        Console.WriteLine("\n== New hotkey and output settings work end-to-end ==");
        TapHotkey(Keys.F8);
        Check(await WaitUntil(() => context.State == RecorderState.Recording, 3000), "new F8 hotkey starts recording");
        await Task.Delay(450);
        TapHotkey(Keys.F8);
        Check(await WaitUntil(() => context.State == RecorderState.Idle, 10000), "new F8 hotkey stops recording and the MP3 encode finishes");
        Check(Application.OpenForms.Count == 0, "no visible windows were used during the live tray-only test");
        string[] editedFiles = Directory.GetFiles(editedOutDir, "edited_*");
        Check(editedFiles.Length == 1 && editedFiles[0].EndsWith(".mp3", StringComparison.OrdinalIgnoreCase),
            $"edited MP3 settings produced one .mp3 recording with the new prefix (found {editedFiles.Length} file(s))");
        Check(Directory.GetFiles(editedOutDir, "*.wav").Length == 0, "no WAV was left behind for the MP3 recording");
        if (editedFiles.Length == 1)
        {
            var mp3Header = new byte[3];
            using (var fs = File.OpenRead(editedFiles[0])) fs.ReadExactly(mp3Header);
            Check(mp3Header[0] == 0xFF || (mp3Header[0] == 'I' && mp3Header[1] == 'D' && mp3Header[2] == '3'),
                "edited take starts with an MPEG frame sync or ID3 tag");
            using var editedMp3 = new AudioFileReader(editedFiles[0]);
            Console.WriteLine($"        {Path.GetFileName(editedFiles[0])}: {editedMp3.TotalTime.TotalSeconds:0.00}s, {editedMp3.WaveFormat.SampleRate} Hz, {editedMp3.WaveFormat.Channels} ch");
            Check(editedMp3.TotalTime.TotalSeconds > 0.25 && editedMp3.TotalTime.TotalSeconds < 4.0,
                "decoded MP3 duration is plausible for the short edited take");
        }
        Check(!Directory.EnumerateFiles(outDir, "*", SearchOption.AllDirectories).Any(f => Path.GetFileName(f).Contains(".partial", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".encoding.mp3", StringComparison.OrdinalIgnoreCase))
              && !Directory.EnumerateFiles(editedOutDir, "*", SearchOption.AllDirectories).Any(f => Path.GetFileName(f).Contains(".partial", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".encoding.mp3", StringComparison.OrdinalIgnoreCase)),
            "no .partial or .encoding files remain after the UI flow");
    }

    private static readonly Hotkey initialStartHotkey = Hotkey.Of(true, true, true, Keys.F9);

    private static void TapHotkey(Keys key)
    {
        const uint keyUp = 0x0002;
        keybd_event(0x11 /* Ctrl */, 0, 0, UIntPtr.Zero);
        keybd_event(0x12 /* Alt */, 0, 0, UIntPtr.Zero);
        keybd_event(0x10 /* Shift */, 0, 0, UIntPtr.Zero);
        try
        {
            byte virtualKey = (byte)(key & Keys.KeyCode);
            keybd_event(virtualKey, 0, 0, UIntPtr.Zero);
            keybd_event(virtualKey, 0, keyUp, UIntPtr.Zero);
        }
        finally
        {
            keybd_event(0x10, 0, keyUp, UIntPtr.Zero);
            keybd_event(0x12, 0, keyUp, UIntPtr.Zero);
            keybd_event(0x11, 0, keyUp, UIntPtr.Zero);
        }
    }

    private static async Task<bool> WaitUntil(Func<bool> condition, int timeoutMs)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return true;
            await Task.Delay(25);
        }
        return condition();
    }

    private static IEnumerable<T> Descendants<T>(Control root) where T : Control
    {
        foreach (Control child in root.Controls)
        {
            if (child is T match) yield return match;
            foreach (T nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void RenderForm(Form form, string path)
    {
        using var bitmap = new Bitmap(form.Width, form.Height, PixelFormat.Format32bppArgb);
        form.DrawToBitmap(bitmap, new Rectangle(0, 0, form.Width, form.Height));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        bitmap.Save(path, ImageFormat.Png);
        Console.WriteLine($"        rendered {Path.GetFileName(path)} ({bitmap.Width}x{bitmap.Height})");
    }

    private static void WriteTone(string path, double seconds, double frequency)
    {
        const int sampleRate = 48000;
        const short channels = 2;
        int frames = (int)(seconds * sampleRate);
        var format = new WaveFormat(sampleRate, 16, channels);
        using var writer = new WaveFileWriter(path, format);
        var buffer = new byte[frames * channels * 2];
        int pos = 0;
        for (int i = 0; i < frames; i++)
        {
            double fade = Math.Min(1.0, Math.Min(i / 480.0, (frames - 1 - i) / 480.0));
            short value = (short)Math.Round(Math.Sin(2 * Math.PI * frequency * i / sampleRate) * 0.25 * fade * short.MaxValue);
            buffer[pos++] = (byte)(value & 0xFF);
            buffer[pos++] = (byte)((value >> 8) & 0xFF);
            buffer[pos++] = (byte)(value & 0xFF);
            buffer[pos++] = (byte)((value >> 8) & 0xFF);
        }
        writer.Write(buffer, 0, buffer.Length);
    }

    private static void Check(bool condition, string description)
    {
        if (condition)
        {
            _passed++;
            Console.WriteLine("   ok   " + description);
        }
        else
        {
            _failed++;
            Console.WriteLine("   FAIL " + description);
        }
    }
}
