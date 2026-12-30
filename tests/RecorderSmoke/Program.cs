using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using NAudio.Wave;
using TrayAudioRecorder;

namespace RecorderSmoke;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--ui")
            return UiSmoke.Run(args);
        if (args.Length > 0 && args[0] == "--list-devices")
        {
            foreach (AudioDeviceInfo device in AudioDeviceCatalog.GetOutputDevices())
                Console.WriteLine($"{device.Id}\t{device.Name}\t{(device.IsDefault ? "default" : "")}");
            return 0;
        }
        return RunCore();
    }

    [STAThread]
    private static int RunCore()
    {
        string root = Path.Combine(Path.GetTempPath(), "TrayAudioRecorderSmoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Console.WriteLine($"Scratch folder: {root}");
        try
        {
            Console.WriteLine("\n== Hotkey parsing ==");
            Run("hotkey formatting", TestHotkeyFormatting);
            Console.WriteLine("\n== Settings ==");
            Run("validation", () => TestValidation(root));
            Run("store round-trip and corrupt recovery", () => TestStore(root));
            Console.WriteLine("\n== Global hotkeys ==");
            Run("register, conflict, and synthetic key press", TestHotkeyManager);
            Console.WriteLine("\n== Format conversion ==");
            Run("5.1 surround downmix for MP3", () => TestSurroundDownmix(root));
            Console.WriteLine("\n== Audio devices ==");
            PrintAudioDevices();
            Console.WriteLine("\n== Audio recording ==");
            string tonePath = Path.Combine(root, "smoke-tone.wav");
            WriteTone(tonePath, seconds: 2.6, frequency: 440);
            var devices = AudioDeviceCatalog.GetOutputDevices();
            if (devices.Count == 0)
            {
                Fail("audio tests", "No active output device was found.");
            }
            else
            {
                string outDir = Path.Combine(root, "recordings");
                // Run the no-playback test before this harness starts making noise of its own.
                // The default output may have background audio on a real machine, so prefer a quiet
                // secondary endpoint (e.g. a virtual output) for the no-sound check.
                var quietDevice = devices.FirstOrDefault(d => !d.IsDefault
                        && d.Name.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
                    ?? devices.FirstOrDefault(d => !d.IsDefault);
                if (quietDevice is null)
                    Console.WriteLine("   note no secondary render endpoint; silence test will use the default output");
                Run("silence auto-stop discards empty WAV take", () => TestSilenceAutoStop(outDir, quietDevice, RecordingFileFormat.Wav));
                Run("silence auto-stop discards empty MP3 take", () => TestSilenceAutoStop(outDir, quietDevice, RecordingFileFormat.Mp3));
                Run("record WAV and MP3 formats", () => TestFormats(outDir, tonePath));
                Run("pause drops captured audio", () => TestPause(outDir, tonePath));
                Run("bad device gives a friendly error", () => TestBadDevice(outDir));
                Run("no temp or partial files remain", () => TestLeftovers(outDir));
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception ex) { Console.WriteLine("Cleanup warning: " + ex.Message); }
        }

        Console.WriteLine($"\n{_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        int before = _failed;
        Console.WriteLine($"-- {name}");
        try
        {
            test();
        }
        catch (Exception ex)
        {
            Fail(name, "threw " + ex);
        }
        if (_failed == before) _passed++;
    }

    private static void Check(bool condition, string description)
    {
        if (condition)
        {
            Console.WriteLine("   ok   " + description);
        }
        else
        {
            Fail(description, "condition was false");
        }
    }

    private static void Fail(string name, string detail)
    {
        _failed++;
        Console.WriteLine($"   FAIL {name}: {detail}");
    }

    // ── Settings / hotkeys ───────────────────────────────────────────────────

    private static void TestHotkeyFormatting()
    {
        var r = Hotkey.Of(true, true, false, Keys.R);
        Check(r.ToString() == "Ctrl + Alt + R", "Ctrl+Alt+R renders nicely");
        Check(r.IsSet && r.ModifierFlags() == 0x3, "modifier flags are correct");
        Check(HotkeyCatalog.TryParse("R", out var parsed) && parsed == Keys.R, "R parses");
        Check(!HotkeyCatalog.TryParse("82", out _), "numeric key names are rejected");
        Check(!HotkeyCatalog.TryParse("Tab", out _), "unsupported keys are rejected");
        Check(HotkeyCatalog.Label(Keys.D1) == "1", "digit labels");
        Check(HotkeyCatalog.Label(Keys.F9) == "F9", "function-key labels");
        Check(Hotkey.Of(false, false, true, Keys.F9).ToString() == "Shift + F9", "Shift+F9 renders");
        Check(Hotkey.None.ToString() == "Not set", "empty shortcut renders as Not set");
    }

    private static void TestValidation(string root)
    {
        string outDir = Path.Combine(root, "validated-out");
        var candidate = new AppSettings { OutputDirectory = outDir, FileNamePrefix = "clip" };
        Check(SettingsValidator.TryNormalizeForSave(candidate, out var clean, out var errors),
            "valid candidate accepted: " + string.Join("; ", errors));
        Check(clean.OutputDirectory == Path.GetFullPath(outDir) && Directory.Exists(outDir),
            "output folder is created and normalized");

        var badPrefix = candidate.Clone();
        badPrefix.FileNamePrefix = "bad:name";
        Check(!SettingsValidator.TryNormalizeForSave(badPrefix, out _, out var prefixErrors)
              && prefixErrors.Any(e => e.Contains("prefix", StringComparison.OrdinalIgnoreCase)),
            "invalid prefix is rejected");

        var emptyPrefix = candidate.Clone();
        emptyPrefix.FileNamePrefix = "   ";
        Check(!SettingsValidator.TryNormalizeForSave(emptyPrefix, out _, out _), "empty prefix is rejected");

        var relative = candidate.Clone();
        relative.OutputDirectory = "relative\\folder";
        Check(!SettingsValidator.TryNormalizeForSave(relative, out _, out var dirErrors)
              && dirErrors.Any(e => e.Contains("full path", StringComparison.OrdinalIgnoreCase)),
            "relative output folder is rejected");

        var duplicate = candidate.Clone();
        duplicate.PauseResumeHotkey = duplicate.StartStopHotkey.Clone();
        Check(!SettingsValidator.TryNormalizeForSave(duplicate, out _, out var dupErrors)
              && dupErrors.Any(e => e.Contains("assigned to both", StringComparison.OrdinalIgnoreCase)),
            "duplicate shortcuts are rejected");

        var emptyShortcuts = candidate.Clone();
        emptyShortcuts.StartStopHotkey = Hotkey.None;
        emptyShortcuts.PauseResumeHotkey = Hotkey.None;
        emptyShortcuts.OpenSettingsHotkey = Hotkey.None;
        Check(SettingsValidator.TryNormalizeForSave(emptyShortcuts, out _, out _),
            "clearing optional/all shortcuts is allowed (tray menu still works)");

        var badMp3 = candidate.Clone();
        badMp3.OutputFormat = RecordingFileFormat.Mp3;
        badMp3.Mp3BitrateKbps = 123;
        Check(!SettingsValidator.TryNormalizeForSave(badMp3, out _, out var bitrateErrors)
              && bitrateErrors.Any(e => e.Contains("MP3 bitrate", StringComparison.OrdinalIgnoreCase)),
            "invalid MP3 bitrate is rejected");
        var goodMp3 = candidate.Clone();
        goodMp3.OutputFormat = RecordingFileFormat.Mp3;
        goodMp3.Mp3BitrateKbps = 320;
        Check(SettingsValidator.TryNormalizeForSave(goodMp3, out var normalizedMp3, out _)
              && normalizedMp3.OutputFormat == RecordingFileFormat.Mp3 && normalizedMp3.Mp3BitrateKbps == 320,
            "MP3 format and bitrate are accepted");

        var silence = candidate.Clone();
        silence.SilenceAutoStopSeconds = 5000;
        Check(!SettingsValidator.TryNormalizeForSave(silence, out _, out _), "out-of-range silence timeout is rejected");
    }

    private static void TestStore(string root)
    {
        string configDir = Path.Combine(root, "config");
        var store = new SettingsStore(configDir);
        Check(!store.SettingsFileExists, "fresh config does not exist yet");

        var original = new AppSettings
        {
            OutputDirectory = Path.Combine(root, "store-out"),
            FileNamePrefix = "clip",
            WavEncoding = WavEncoding.Pcm24,
            OutputFormat = RecordingFileFormat.Mp3,
            Mp3BitrateKbps = 256,
            SilenceAutoStopSeconds = 12,
            NotifyOnStateChange = false,
            ShowRecordingBar = false,
            StartRecordingOnLaunch = true,
            StartWithWindows = false,
            AudioDeviceId = "test-device-id",
            AudioDeviceName = "Test Device",
            PauseResumeHotkey = Hotkey.Of(false, true, true, Keys.F10),
            OpenSettingsHotkey = Hotkey.None,
        };
        original.StartStopHotkey = Hotkey.Of(true, false, true, Keys.D5);

        store.Save(original);
        Check(File.Exists(store.SettingsPath), "settings.json written");
        string json = File.ReadAllText(store.SettingsPath);
        Check(json.Contains("\"Pcm24\"", StringComparison.Ordinal), "enum saved as readable string");
        var loaded = store.Load(out string? warning);
        Check(warning is null, "no warning on valid load");
        Check(loaded.OutputDirectory == original.OutputDirectory && loaded.FileNamePrefix == "clip"
              && loaded.WavEncoding == WavEncoding.Pcm24 && loaded.SilenceAutoStopSeconds == 12
              && loaded.OutputFormat == RecordingFileFormat.Mp3 && loaded.Mp3BitrateKbps == 256
              && loaded.NotifyOnStateChange == false && loaded.ShowRecordingBar == false
              && loaded.StartRecordingOnLaunch && loaded.AudioDeviceId == "test-device-id",
            "values survive round-trip");
        Check(loaded.StartStopHotkey.Equals(Hotkey.Of(true, false, true, Keys.D5))
              && loaded.PauseResumeHotkey.Equals(Hotkey.Of(false, true, true, Keys.F10))
              && loaded.OpenSettingsHotkey.Equals(Hotkey.None),
            "hotkeys survive round-trip");

        string brokenDir = Path.Combine(root, "broken-config");
        Directory.CreateDirectory(brokenDir);
        File.WriteAllText(Path.Combine(brokenDir, "settings.json"), "{ this is not json");
        var brokenStore = new SettingsStore(brokenDir);
        var recovered = brokenStore.Load(out string? brokenWarning);
        Check(!string.IsNullOrEmpty(brokenWarning), "corrupt file produces a warning");
        Check(recovered.StartStopHotkey.Equals(new AppSettings().StartStopHotkey)
              && recovered.OutputDirectory == AppSettings.DefaultOutputDirectory
              && recovered.OutputFormat == RecordingFileFormat.Wav
              && recovered.Mp3BitrateKbps == 192,
            "corrupt file falls back to defaults");
        Check(Directory.GetFiles(brokenDir, "settings.broken-*.json").Length == 1,
            "corrupt file is backed up");
    }

    private static void TestHotkeyManager()
    {
        using var manager = new HotkeyManager();
        var bindings = new List<HotkeyBinding>
        {
            new(HotkeyAction.ToggleRecording, Hotkey.Of(true, true, true, Keys.F9)),
            new(HotkeyAction.TogglePause, Hotkey.Of(true, true, true, Keys.F10)),
            new(HotkeyAction.OpenSettings, Hotkey.Of(true, true, true, Keys.F11)),
        };
        var errors = manager.Apply(bindings);
        Check(errors.Count == 0, "three test shortcuts registered" + (errors.Count > 0 ? ": " + string.Join("; ", errors) : ""));
        Check(manager.IsActive, "manager reports active");

        // Applying a bad set must leave the previous valid set working.
        var duplicateErrors = manager.Apply(new[]
        {
            new HotkeyBinding(HotkeyAction.ToggleRecording, Hotkey.Of(true, true, true, Keys.F9)),
            new HotkeyBinding(HotkeyAction.TogglePause, Hotkey.Of(true, true, true, Keys.F9)),
        });
        Check(duplicateErrors.Count > 0 && duplicateErrors[0].Contains("assigned to both"),
            "duplicate set is rejected before touching the registry");
        Check(manager.IsActive, "previous set remains active after a rejected change");

        // A second manager cannot steal the same combo; that must be reported, not silently ignored.
        using (var competitor = new HotkeyManager())
        {
            var conflict = competitor.Apply(new[]
            {
                new HotkeyBinding(HotkeyAction.ToggleRecording, Hotkey.Of(true, true, true, Keys.F9)),
            });
            Check(conflict.Count > 0 && !competitor.IsActive, "conflict with another registration is reported");
        }

        var actions = new List<HotkeyAction>();
        manager.Pressed += action => actions.Add(action);

        // Exercise real WM_HOTKEY delivery through the input queue. If synthetic input is blocked in
        // this session the registration checks above still ran; report it explicitly.
        try
        {
            TapWithModifiers(0x78 /* F9 */, 0x11 /* Ctrl */, 0x12 /* Alt */, 0x10 /* Shift */);
            PumpMessages(900);
            Check(actions.Count == 1 && actions[0] == HotkeyAction.ToggleRecording,
                $"synthetic Ctrl+Alt+Shift+F9 delivered ToggleRecording (got: {(actions.Count == 0 ? "nothing" : string.Join(", ", actions))})");
            if (actions.Count == 1) actions.Clear();

            TapWithModifiers(0x7A /* F11 */, 0x11, 0x12, 0x10);
            PumpMessages(500);
            Check(actions.Count == 1 && actions[0] == HotkeyAction.OpenSettings,
                "synthetic Ctrl+Alt+Shift+F11 delivered OpenSettings");
        }
        catch (Exception ex)
        {
            Console.WriteLine("   note synthetic input failed: " + ex.Message);
        }

        manager.UnregisterAll();
        Check(!manager.IsActive, "UnregisterAll clears the shortcuts");

        // The built-in defaults should be usable on this machine too (no clash with running apps).
        using var defaults = new HotkeyManager();
        var defaultErrors = defaults.Apply(HotkeyManager.BindingsFor(new AppSettings()));
        if (defaultErrors.Count > 0 && Process.GetProcessesByName("TrayAudioRecorder").Length > 0)
        {
            // The user may already be running the app (which owns Ctrl+Alt+R/P/S). That is not a
            // regression; conflict reporting and rollback are covered by the checks above.
            Console.WriteLine("   note default shortcuts are currently owned by a running TrayAudioRecorder instance; skipped the free-combo check");
        }
        else
        {
            Check(defaultErrors.Count == 0,
                "default shortcuts Ctrl+Alt+R / P / S register on this machine"
                + (defaultErrors.Count > 0 ? ": " + string.Join("; ", defaultErrors) : ""));
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    private static void TapWithModifiers(byte key, params byte[] modifiers)
    {
        const uint keyUp = 0x0002;
        foreach (byte modifier in modifiers) keybd_event(modifier, 0, 0, UIntPtr.Zero);
        try
        {
            keybd_event(key, 0, 0, UIntPtr.Zero);
            keybd_event(key, 0, keyUp, UIntPtr.Zero);
        }
        finally
        {
            for (int i = modifiers.Length - 1; i >= 0; i--)
                keybd_event(modifiers[i], 0, keyUp, UIntPtr.Zero);
        }
    }

    private static void PumpMessages(int milliseconds)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < milliseconds)
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
    }

    // ── Audio tests ──────────────────────────────────────────────────────────

    private static void PrintAudioDevices()
    {
        var devices = AudioDeviceCatalog.GetOutputDevices();
        Console.WriteLine($"   {devices.Count} active render endpoint(s):");
        foreach (var d in devices)
            Console.WriteLine($"   {(d.IsDefault ? "*" : " ")} {d.Name}");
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
            short value = (short)Math.Round(Math.Sin(2 * Math.PI * frequency * i / sampleRate) * 0.28 * fade * short.MaxValue);
            buffer[pos++] = (byte)(value & 0xFF);
            buffer[pos++] = (byte)((value >> 8) & 0xFF);
            buffer[pos++] = (byte)(value & 0xFF);
            buffer[pos++] = (byte)((value >> 8) & 0xFF);
        }
        writer.Write(buffer, 0, buffer.Length);
    }

    private static WaveOutEvent StartPlayback(string path, out WaveFileReader reader)
    {
        reader = new WaveFileReader(path);
        var output = new WaveOutEvent();
        output.Init(reader);
        output.Play();
        return output;
    }

    private static RecordingStoppedEventArgs? RecordTone(
        AudioRecorderEngine engine,
        AppSettings settings,
        string tonePath,
        Action<WaveOutEvent>? between = null)
    {
        var done = new TaskCompletionSource<RecordingStoppedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<RecordingStoppedEventArgs> handler = (_, e) => done.TrySetResult(e);
        engine.RecordingStopped += handler;
        try
        {
            engine.Start(settings);
            Thread.Sleep(350);
            WaveOutEvent? output = null;
            WaveFileReader? reader = null;
            try
            {
                output = StartPlayback(tonePath, out reader);
                between?.Invoke(output);
                if (output.PlaybackState == PlaybackState.Playing)
                {
                    var sw = Stopwatch.StartNew();
                    while (output.PlaybackState == PlaybackState.Playing && sw.Elapsed < TimeSpan.FromSeconds(15))
                        Thread.Sleep(20);
                }
            }
            finally
            {
                try { output?.Stop(); } catch { /* ignore */ }
                try { output?.Dispose(); } catch { /* ignore */ }
                try { reader?.Dispose(); } catch { /* ignore */ }
            }
            Thread.Sleep(350);
            engine.Stop();
            if (!done.Task.Wait(TimeSpan.FromSeconds(12))) return null;
            return done.Task.Result;
        }
        finally
        {
            engine.RecordingStopped -= handler;
        }
    }

    private static void TestFormats(string outDir, string tonePath)
    {
        foreach (WavEncoding encoding in new[] { WavEncoding.Pcm16, WavEncoding.Pcm24, WavEncoding.Float32 })
        {
            using var engine = new AudioRecorderEngine();
            var settings = new AppSettings
            {
                OutputDirectory = outDir,
                FileNamePrefix = "fmt_" + encoding,
                WavEncoding = encoding,
                OutputFormat = RecordingFileFormat.Wav,
                AudioDeviceId = "",
                SilenceAutoStopSeconds = 0,
                NotifyOnStateChange = false,
            };
            var result = RecordTone(engine, settings, tonePath);
            Check(result is not null, $"{encoding}: RecordingStopped arrived with a result");
            if (result is null) continue;
            if (result.Error is not null) Fail(encoding + " error", result.Error.ToString());
            Check(result.Error is null, $"{encoding}: no recording error");
            Check(result.FilePath is not null && File.Exists(result.FilePath), $"{encoding}: WAV exists at {result.FilePath}");
            Check(result.Duration.TotalSeconds is > 1.4 and < 6.0, $"{encoding}: duration {result.Duration.TotalSeconds:0.00}s looks right");
            if (result.FilePath is null || !File.Exists(result.FilePath)) continue;

            string path = result.FilePath;
            var header = new byte[12];
            using (var fs = File.OpenRead(path)) fs.ReadExactly(header);
            Check(Encoding.ASCII.GetString(header, 0, 4) == "RIFF" && Encoding.ASCII.GetString(header, 8, 4) == "WAVE",
                $"{encoding}: RIFF/WAVE header");

            using var reader = new WaveFileReader(path);
            int expectedBits = encoding switch { WavEncoding.Pcm16 => 16, WavEncoding.Pcm24 => 24, _ => 32 };
            if (encoding == WavEncoding.Float32)
                Check(reader.WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat && reader.WaveFormat.BitsPerSample == expectedBits,
                    $"{encoding}: format is 32-bit IEEE float");
            else
                Check(reader.WaveFormat.Encoding == WaveFormatEncoding.Pcm && reader.WaveFormat.BitsPerSample == expectedBits,
                    $"{encoding}: format is {expectedBits}-bit PCM");
            Check(Math.Abs((reader.TotalTime - result.Duration).TotalMilliseconds) < 250,
                $"{encoding}: header duration {reader.TotalTime.TotalSeconds:0.00}s matches {result.Duration.TotalSeconds:0.00}s");
            float peak = PeakOf(reader, encoding);
            Check(peak > 0.01f, $"{encoding}: contains the played tone (peak {peak:0.000})");
            Check(peak <= 1.0f, $"{encoding}: peaks do not exceed full scale ({peak:0.000})");
            Console.WriteLine($"        size {new FileInfo(path).Length / 1024.0:0.0} KB, {reader.WaveFormat.SampleRate} Hz, {reader.WaveFormat.Channels} ch");
        }

        foreach (int bitrate in Mp3Options.BitratesKbps)
        {
            string prefix = "fmt_mp3_" + bitrate;
            using var engine = new AudioRecorderEngine();
            var settings = new AppSettings
            {
                OutputDirectory = outDir,
                FileNamePrefix = prefix,
                OutputFormat = RecordingFileFormat.Mp3,
                Mp3BitrateKbps = bitrate,
                WavEncoding = WavEncoding.Pcm16,
                AudioDeviceId = "",
                SilenceAutoStopSeconds = 0,
                NotifyOnStateChange = false,
            };
            var result = RecordTone(engine, settings, tonePath);
            Check(result is not null, $"MP3 {bitrate}k: RecordingStopped arrived after encoding");
            if (result is null) continue;
            if (result.Error is not null) Fail($"MP3 {bitrate}k error", result.Error.ToString());
            Check(result.Error is null, $"MP3 {bitrate}k: no recording/encoding error");
            Check(engine.State == RecorderState.Idle, $"MP3 {bitrate}k: engine is Idle after the encode finishes");
            Check(result.FilePath is not null && File.Exists(result.FilePath) && result.FilePath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase),
                $"MP3 {bitrate}k: .mp3 file exists at {result.FilePath}");
            Check(result.Duration.TotalSeconds is > 1.4 and < 6.0, $"MP3 {bitrate}k: capture duration {result.Duration.TotalSeconds:0.00}s looks right");
            if (result.FilePath is null || !File.Exists(result.FilePath)) continue;

            string path = result.FilePath;
            var info = new FileInfo(path);
            var header = new byte[3];
            using (var fs = File.OpenRead(path)) fs.ReadExactly(header);
            bool looksLikeMp3 = (header[0] == 'I' && header[1] == 'D' && header[2] == '3')
                || (header[0] == 0xFF && (header[1] & 0xE0) == 0xE0);
            Check(!(header[0] == 'R' && header[1] == 'I' && header[2] == 'F') && looksLikeMp3,
                $"MP3 {bitrate}k: file has an ID3 tag or MPEG frame sync, not a WAV header");

            using var decoded = new AudioFileReader(path);
            float peak = 0f;
            var samples = new float[16384];
            int read;
            while ((read = decoded.Read(samples, 0, samples.Length)) > 0)
            {
                for (int i = 0; i < read; i++)
                {
                    float abs = Math.Abs(samples[i]);
                    if (abs > peak) peak = abs;
                }
            }
            Check(Math.Abs((decoded.TotalTime - result.Duration).TotalMilliseconds) < 800,
                $"MP3 {bitrate}k: decoded duration {decoded.TotalTime.TotalSeconds:0.00}s matches capture {result.Duration.TotalSeconds:0.00}s");
            Check(peak > 0.01f, $"MP3 {bitrate}k: decoded audio contains the played tone (peak {peak:0.000})");
            double expectedBytes = bitrate * 1000.0 / 8.0 * result.Duration.TotalSeconds;
            Check(info.Length > expectedBytes * 0.55 && info.Length < expectedBytes * 1.8 + 32768,
                $"MP3 {bitrate}k: file size {info.Length} is plausible for the requested bitrate");
            var temps = Directory.GetFiles(outDir, prefix + "*", SearchOption.TopDirectoryOnly)
                .Where(f => f.EndsWith(".partial.wav", StringComparison.OrdinalIgnoreCase)
                            || f.EndsWith(".encoding.mp3", StringComparison.OrdinalIgnoreCase)
                            || f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            Check(temps.Length == 0, $"MP3 {bitrate}k: no WAV/partial files remain after encoding");
            Console.WriteLine($"        size {info.Length / 1024.0:0.0} KB, decoded {decoded.WaveFormat.SampleRate} Hz, {decoded.WaveFormat.Channels} ch, {result.Duration.TotalSeconds:0.00}s");
        }
    }

    private static float PeakOf(WaveFileReader reader, WavEncoding encoding)
    {
        float peak = 0f;
        // WaveFileReader only returns whole blocks, so the read size must be a block multiple.
        int blockAlign = reader.WaveFormat.BlockAlign;
        var buffer = new byte[(64 * 1024 / blockAlign) * blockAlign];
        int read;
        int sampleBytes = encoding switch { WavEncoding.Pcm16 => 2, WavEncoding.Pcm24 => 3, _ => 4 };
        var pending = new List<byte>();
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            pending.AddRange(buffer.AsSpan(0, read).ToArray());
            int usable = (pending.Count / sampleBytes) * sampleBytes;
            for (int pos = 0; pos < usable; pos += sampleBytes)
            {
                float value;
                if (encoding == WavEncoding.Pcm16)
                    value = BitConverter.ToInt16(pending.GetRange(pos, 2).ToArray()) / 32768f;
                else if (encoding == WavEncoding.Pcm24)
                {
                    int raw = pending[pos] | (pending[pos + 1] << 8) | ((sbyte)pending[pos + 2] << 16);
                    value = raw / 8388608f;
                }
                else
                    value = BitConverter.ToSingle(pending.GetRange(pos, 4).ToArray());
                float abs = Math.Abs(value);
                if (abs > peak) peak = abs;
            }
            if (usable > 0) pending.RemoveRange(0, usable);
        }
        return peak;
    }

    private static void TestSurroundDownmix(string root)
    {
        const int frames = 200;
        float[] input = { 0.20f, 0.10f, 0.10f, 0.20f, 0.10f, 0.05f }; // FL, FR, FC, LFE, BL, BR
        float expectedLeft = input[0] + input[2] * 0.70710678f + input[3] * 0.5f + input[4] * 0.70710678f;
        float expectedRight = input[1] + input[2] * 0.70710678f + input[3] * 0.5f + input[5] * 0.70710678f;

        var inputFormat = WaveFormat.CreateIeeeFloatWaveFormat(48000, 6);
        var outputFormat = new WaveFormat(48000, 16, 2);
        var source = new byte[frames * 6 * 4];
        for (int frame = 0; frame < frames; frame++)
        {
            for (int ch = 0; ch < 6; ch++)
                BitConverter.GetBytes(input[ch]).CopyTo(source, (frame * 6 + ch) * 4);
        }

        string path = Path.Combine(root, "downmix-test.wav");
        byte[] scratch = Array.Empty<byte>();
        float peak;
        MethodInfo method = typeof(AudioRecorderEngine).GetMethod(
            "ConvertAndWrite", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new MissingMethodException("ConvertAndWrite");
        using (var writer = new WaveFileWriter(path, outputFormat))
        {
            object?[] args = { source, source.Length, inputFormat, outputFormat, WavEncoding.Pcm16, scratch, writer };
            peak = (float)method.Invoke(null, args)!;
        }

        using var reader = new WaveFileReader(path);
        var data = new byte[reader.Length];
        int blockAlign = reader.WaveFormat.BlockAlign;
        int readChunk = (4096 / blockAlign) * blockAlign;
        int filled = 0;
        while (filled < data.Length)
        {
            int read = reader.Read(data, filled, Math.Min(readChunk, data.Length - filled));
            if (read <= 0) break;
            filled += read;
        }
        float left = BitConverter.ToInt16(data, 0) / 32768f;
        float right = BitConverter.ToInt16(data, 2) / 32768f;
        Console.WriteLine($"        expected L/R {expectedLeft:0.0000}/{expectedRight:0.0000}, got {left:0.0000}/{right:0.0000}");
        Check(reader.WaveFormat.Channels == 2 && reader.WaveFormat.BitsPerSample == 16, "surround MP3 intermediate is 16-bit stereo");
        Check(filled == frames * 4, "downmix kept the frame count");
        Check(Math.Abs(left - expectedLeft) < 0.001f && Math.Abs(right - expectedRight) < 0.001f,
            "5.1 channels are weighted into left/right as documented");
        Check(Math.Abs(peak - Math.Max(expectedLeft, expectedRight)) < 0.001f, "downmix peak reflects the stereo result");
    }

    private static void TestPause(string outDir, string tonePath)
    {
        using var engine = new AudioRecorderEngine();
        var settings = new AppSettings
        {
            OutputDirectory = outDir,
            FileNamePrefix = "pause_test",
            WavEncoding = WavEncoding.Pcm16,
            NotifyOnStateChange = false,
        };
        var done = new TaskCompletionSource<RecordingStoppedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.RecordingStopped += (_, e) => done.TrySetResult(e);
        var wall = Stopwatch.StartNew();
        engine.Start(settings);
        Thread.Sleep(300);
        var output = StartPlayback(tonePath, out var reader);
        Thread.Sleep(450);
        engine.Pause();
        Check(engine.State == RecorderState.Paused, "state becomes Paused");
        Thread.Sleep(750);
        float pausedPeak = engine.ConsumePeak();
        Check(pausedPeak == 0f, "no processed peak accumulates while paused");
        engine.Resume();
        Check(engine.State == RecorderState.Recording, "state returns to Recording");
        var wait = Stopwatch.StartNew();
        while (output.PlaybackState == PlaybackState.Playing && wait.Elapsed < TimeSpan.FromSeconds(10)) Thread.Sleep(20);
        output.Dispose();
        reader.Dispose();
        Thread.Sleep(350);
        engine.Stop();
        double wallSeconds = wall.Elapsed.TotalSeconds;
        Check(done.Task.Wait(TimeSpan.FromSeconds(12)), "stop event arrived after pause/resume");
        if (!done.Task.IsCompleted) return;
        var result = done.Task.Result;
        Check(result.Error is null, "pause test has no error" + (result.Error is null ? "" : ": " + result.Error.Message));
        Check(result.FilePath != null && File.Exists(result.FilePath), "pause test saved a WAV");
        Console.WriteLine($"        file {result.Duration.TotalSeconds:0.00}s vs wall {wallSeconds:0.00}s");
        Check(result.Duration.TotalSeconds > 1.2, "recorded audio length is plausible");
        Check(wallSeconds - result.Duration.TotalSeconds > 0.35,
            "paused interval is not in the file (wall minus file duration > 0.35s)");
    }

    private static void TestSilenceAutoStop(string outDir, AudioDeviceInfo? device, RecordingFileFormat format)
    {
        string silentDir = Path.Combine(outDir, format == RecordingFileFormat.Mp3 ? "silence-mp3" : "silence-wav");
        Directory.CreateDirectory(silentDir);
        using var engine = new AudioRecorderEngine();
        var done = new TaskCompletionSource<RecordingStoppedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.RecordingStopped += (_, e) => done.TrySetResult(e);
        var settings = new AppSettings
        {
            OutputDirectory = silentDir,
            FileNamePrefix = "silent",
            WavEncoding = WavEncoding.Pcm16,
            OutputFormat = format,
            Mp3BitrateKbps = 192,
            SilenceAutoStopSeconds = 1,
            NotifyOnStateChange = false,
            AudioDeviceId = device?.Id ?? "",
            AudioDeviceName = device?.Name ?? "",
        };
        Console.WriteLine($"        using {(device is null ? "default output" : "quiet endpoint: " + device.Name)}");
        var started = Stopwatch.StartNew();
        engine.Start(settings);
        float loudest = 0f;
        while (!done.Task.IsCompleted && started.Elapsed < TimeSpan.FromSeconds(8))
        {
            loudest = Math.Max(loudest, engine.ConsumePeak());
            Thread.Sleep(60);
        }
        bool arrived = done.Task.IsCompleted;
        Console.WriteLine($"        loudest peak seen while waiting: {loudest:0.000000} (silence threshold {0.001f:0.000000})");
        if (!arrived)
        {
            engine.Stop();
            done.Task.Wait(TimeSpan.FromSeconds(5));
        }
        Check(arrived, "silence auto-stop stopped the recording");
        if (!arrived) return;
        var result = done.Task.Result;
        Console.WriteLine($"        stopped after {started.Elapsed.TotalSeconds:0.00}s; discarded={result.DiscardedForSilence}, file={result.FilePath ?? "(none)"}, error={result.Error?.Message ?? "(none)"}");
        Check(result.DiscardedForSilence, "completely silent take is discarded");
        Check(result.FilePath is null, "no silence-only file is reported");
        Check(result.Error is null, "silence auto-stop is not treated as an error");
        Check(started.Elapsed.TotalSeconds >= 0.9 && started.Elapsed.TotalSeconds < 7.0, "auto-stop happened after about the configured second");
        Check(Directory.GetFiles(silentDir).Length == 0, "silent take left no audio or partial file behind");
    }

    private static void TestBadDevice(string outDir)
    {
        using var engine = new AudioRecorderEngine();
        var settings = new AppSettings
        {
            OutputDirectory = outDir,
            AudioDeviceId = "{" + Guid.NewGuid() + "}",
            AudioDeviceName = "Ghost headphones",
            NotifyOnStateChange = false,
        };
        bool threw = false;
        try
        {
            engine.Start(settings);
            engine.Stop();
            engine.WaitForIdle(TimeSpan.FromSeconds(5));
        }
        catch (RecorderException ex)
        {
            threw = true;
            Console.WriteLine("        message: " + ex.Message);
            Check(ex.Message.Contains("Ghost headphones", StringComparison.Ordinal), "error names the unavailable device");
        }
        Check(threw, "missing selected device throws RecorderException");
        Check(engine.State == RecorderState.Idle, "engine stays idle after a failed start");
        Check(Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).All(f => !f.EndsWith(".partial", StringComparison.OrdinalIgnoreCase)),
            "failed start leaves no partial file");
    }

    private static void TestLeftovers(string outDir)
    {
        string[] all = Directory.GetFiles(outDir, "*", SearchOption.AllDirectories);
        string[] partials = all.Where(f => Path.GetFileName(f).Contains(".partial", StringComparison.OrdinalIgnoreCase)
                                           || f.EndsWith(".encoding.mp3", StringComparison.OrdinalIgnoreCase)).ToArray();
        Check(partials.Length == 0, "no .partial / .encoding files remain in the recordings folder");
        string[] wavs = Directory.GetFiles(outDir, "*.wav", SearchOption.TopDirectoryOnly);
        string[] mp3s = Directory.GetFiles(outDir, "*.mp3", SearchOption.TopDirectoryOnly);
        Console.WriteLine($"        {wavs.Length} WAV + {mp3s.Length} MP3 finished recordings in {outDir}");
        Check(wavs.Length == 4, "exactly the four non-discarded WAV test recordings exist");
        Check(mp3s.Length == 4, "exactly the four MP3 bitrate test recordings exist");
        Check(wavs.Concat(mp3s).All(p => Path.GetFileName(p).Contains("_20")), "filenames use prefix + timestamp");
        Check(Directory.GetDirectories(outDir, "silence-*").All(d => Directory.GetFiles(d).Length == 0),
            "no unexpected files in the silence test folders");
    }
}
