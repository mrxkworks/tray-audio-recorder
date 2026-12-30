using System.Drawing;
using System.Text.Json.Serialization;
using System.Windows.Forms;

namespace TrayAudioRecorder;

public enum WavEncoding
{
    Pcm16,
    Pcm24,
    Float32,
}

public enum RecordingFileFormat
{
    Wav,
    Mp3,
}

public static class Mp3Options
{
    public static readonly int[] BitratesKbps = { 128, 192, 256, 320 };
    public const int DefaultBitrateKbps = 192;

    public static bool IsSupportedBitrate(int kbps) => Array.IndexOf(BitratesKbps, kbps) >= 0;
}

/// <summary>A configurable global shortcut. Ctrl/Alt/Shift plus a supported key.</summary>
public sealed class Hotkey : IEquatable<Hotkey>
{
    public bool Ctrl { get; set; }
    public bool Alt { get; set; }
    public bool Shift { get; set; }

    /// <summary>The Keys enum name, e.g. "R" or "F9". Empty means "not set".</summary>
    public string Key { get; set; } = "";

    [JsonIgnore]
    public bool IsSet => HotkeyCatalog.TryParse(Key, out _);

    public static Hotkey None => new();

    public static Hotkey Of(bool ctrl, bool alt, bool shift, Keys key) => new()
    {
        Ctrl = ctrl,
        Alt = alt,
        Shift = shift,
        Key = key.ToString(),
    };

    public Hotkey Clone() => new()
    {
        Ctrl = Ctrl,
        Alt = Alt,
        Shift = Shift,
        Key = Key,
    };

    public bool Equals(Hotkey? other)
    {
        if (other is null) return false;
        return Ctrl == other.Ctrl && Alt == other.Alt && Shift == other.Shift
            && string.Equals(Key, other.Key, StringComparison.OrdinalIgnoreCase);
    }

    public override bool Equals(object? obj) => Equals(obj as Hotkey);

    public override int GetHashCode() => HashCode.Combine(Ctrl, Alt, Shift, Key.ToUpperInvariant());

    public override string ToString()
    {
        if (!HotkeyCatalog.TryParse(Key, out var key)) return "Not set";
        var parts = new List<string>(4);
        if (Ctrl) parts.Add("Ctrl");
        if (Alt) parts.Add("Alt");
        if (Shift) parts.Add("Shift");
        parts.Add(HotkeyCatalog.Label(key));
        return string.Join(" + ", parts);
    }

    /// <summary>Win32 MOD_ flags used by RegisterHotKey.</summary>
    public uint ModifierFlags()
    {
        uint flags = 0;
        if (Alt) flags |= 0x1;
        if (Ctrl) flags |= 0x2;
        if (Shift) flags |= 0x4;
        return flags;
    }

    public bool TryGetKey(out Keys key) => HotkeyCatalog.TryParse(Key, out key);
}

public static class HotkeyCatalog
{
    public static bool IsSupported(Keys key)
    {
        if (key >= Keys.A && key <= Keys.Z) return true;
        if (key >= Keys.D0 && key <= Keys.D9) return true;
        if (key >= Keys.NumPad0 && key <= Keys.NumPad9) return true;
        if (key >= Keys.F1 && key <= Keys.F24) return true;
        return key is Keys.Up or Keys.Down or Keys.Left or Keys.Right
            or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown or Keys.Insert;
    }

    public static bool TryParse(string? name, out Keys key)
    {
        key = Keys.None;
        if (string.IsNullOrWhiteSpace(name)) return false;
        // Only names are accepted; Enum.TryParse would also turn arbitrary numbers into keys.
        if (!Enum.TryParse<Keys>(name, ignoreCase: true, out var parsed)) return false;
        if (!string.Equals(parsed.ToString(), name, StringComparison.OrdinalIgnoreCase)) return false;
        if (!IsSupported(parsed)) return false;
        key = parsed;
        return true;
    }

    public static string Label(Keys key)
    {
        if (key >= Keys.D0 && key <= Keys.D9) return ((int)(key - Keys.D0)).ToString();
        if (key >= Keys.NumPad0 && key <= Keys.NumPad9) return "Num " + (int)(key - Keys.NumPad0);
        if (key >= Keys.F1 && key <= Keys.F24) return "F" + ((int)(key - Keys.F1) + 1);
        return key switch
        {
            Keys.PageUp => "Page Up",
            Keys.PageDown => "Page Down",
            _ => key.ToString(),
        };
    }
}

/// <summary>Everything the app remembers between runs.</summary>
public sealed class AppSettings
{
    public string OutputDirectory { get; set; } = DefaultOutputDirectory;
    public string FileNamePrefix { get; set; } = "recording";

    /// <summary>Empty means "use the current default Windows output device".</summary>
    public string AudioDeviceId { get; set; } = "";
    public string AudioDeviceName { get; set; } = "";

    public Hotkey StartStopHotkey { get; set; } = Hotkey.Of(true, true, false, Keys.R);
    public Hotkey PauseResumeHotkey { get; set; } = Hotkey.Of(true, true, false, Keys.P);
    public Hotkey OpenSettingsHotkey { get; set; } = Hotkey.Of(true, true, false, Keys.S);

    public WavEncoding WavEncoding { get; set; } = WavEncoding.Pcm16;
    public RecordingFileFormat OutputFormat { get; set; } = RecordingFileFormat.Wav;
    public int Mp3BitrateKbps { get; set; } = Mp3Options.DefaultBitrateKbps;
    public int SilenceAutoStopSeconds { get; set; }

    public bool NotifyOnStateChange { get; set; } = true;
    public bool ShowRecordingBar { get; set; } = true;
    public bool StartRecordingOnLaunch { get; set; }
    public bool StartWithWindows { get; set; }

    public static string DefaultOutputDirectory
    {
        get
        {
            string music = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
            if (string.IsNullOrWhiteSpace(music))
                music = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrWhiteSpace(music))
                music = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(music, "Tray Audio Recorder");
        }
    }

    public AppSettings Clone() => new()
    {
        OutputDirectory = OutputDirectory,
        FileNamePrefix = FileNamePrefix,
        AudioDeviceId = AudioDeviceId,
        AudioDeviceName = AudioDeviceName,
        StartStopHotkey = StartStopHotkey.Clone(),
        PauseResumeHotkey = PauseResumeHotkey.Clone(),
        OpenSettingsHotkey = OpenSettingsHotkey.Clone(),
        WavEncoding = WavEncoding,
        OutputFormat = OutputFormat,
        Mp3BitrateKbps = Mp3BitrateKbps,
        SilenceAutoStopSeconds = SilenceAutoStopSeconds,
        NotifyOnStateChange = NotifyOnStateChange,
        ShowRecordingBar = ShowRecordingBar,
        StartRecordingOnLaunch = StartRecordingOnLaunch,
        StartWithWindows = StartWithWindows,
    };

    /// <summary>Repairs a settings object loaded from disk without throwing.</summary>
    public void Normalize()
    {
        OutputDirectory = string.IsNullOrWhiteSpace(OutputDirectory)
            ? DefaultOutputDirectory
            : OutputDirectory.Trim();
        FileNamePrefix = string.IsNullOrWhiteSpace(FileNamePrefix)
            ? "recording"
            : FileNamePrefix.Trim();
        AudioDeviceId = (AudioDeviceId ?? "").Trim();
        AudioDeviceName = (AudioDeviceName ?? "").Trim();
        if (!Enum.IsDefined(WavEncoding)) WavEncoding = WavEncoding.Pcm16;
        if (!Enum.IsDefined(OutputFormat)) OutputFormat = RecordingFileFormat.Wav;
        if (!Mp3Options.IsSupportedBitrate(Mp3BitrateKbps)) Mp3BitrateKbps = Mp3Options.DefaultBitrateKbps;
        SilenceAutoStopSeconds = Math.Clamp(SilenceAutoStopSeconds, 0, 3600);
        StartStopHotkey ??= Hotkey.None;
        PauseResumeHotkey ??= Hotkey.None;
        OpenSettingsHotkey ??= Hotkey.None;
        NormalizeHotkey(StartStopHotkey);
        NormalizeHotkey(PauseResumeHotkey);
        NormalizeHotkey(OpenSettingsHotkey);
    }

    private static void NormalizeHotkey(Hotkey hotkey)
    {
        hotkey.Key ??= "";
        if (!hotkey.IsSet) hotkey.Key = "";
    }
}

public static class SettingsValidator
{
    /// <summary>Validates user-edited settings and returns a cleaned, saved-ready copy.</summary>
    public static bool TryNormalizeForSave(
        AppSettings candidate,
        out AppSettings normalized,
        out List<string> errors)
    {
        errors = new List<string>();
        normalized = candidate.Clone();

        string prefix = (normalized.FileNamePrefix ?? "").Trim();
        if (prefix.Length == 0)
        {
            errors.Add("Enter a file name prefix (for example, \"recording\").");
        }
        else if (prefix.Length > 64)
        {
            errors.Add("The file name prefix must be 64 characters or fewer.");
        }
        else if (prefix.EndsWith('.') || prefix.EndsWith(' '))
        {
            errors.Add("The file name prefix cannot end with a dot or a space.");
        }
        else if (prefix.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            errors.Add("The file name prefix contains characters that Windows does not allow in file names.");
        }
        normalized.FileNamePrefix = prefix;

        string dirInput = Environment.ExpandEnvironmentVariables((normalized.OutputDirectory ?? "").Trim());
        if (dirInput.Length == 0)
        {
            errors.Add("Choose an output folder.");
        }
        else
        {
            try
            {
                if (!Path.IsPathFullyQualified(dirInput))
                {
                    errors.Add("Enter a full path for the output folder (for example, C:\\Users\\you\\Music\\Recordings).");
                }
                else
                {
                    string full = Path.GetFullPath(dirInput);
                    Directory.CreateDirectory(full);
                    normalized.OutputDirectory = full;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                           or NotSupportedException or System.Security.SecurityException)
            {
                errors.Add("The output folder cannot be used: " + ex.Message);
            }
        }

        if (!Enum.IsDefined(normalized.WavEncoding))
            errors.Add("Choose a valid WAV format.");
        if (!Enum.IsDefined(normalized.OutputFormat))
            errors.Add("Choose a valid recording format (WAV or MP3).");
        else if (normalized.OutputFormat == RecordingFileFormat.Mp3 && !Mp3Options.IsSupportedBitrate(normalized.Mp3BitrateKbps))
            errors.Add("Choose a valid MP3 bitrate (128, 192, 256 or 320 kbps).");

        if (normalized.SilenceAutoStopSeconds < 0 || normalized.SilenceAutoStopSeconds > 3600)
            errors.Add("Silence auto-stop must be between 0 and 3600 seconds.");

        var seen = new Dictionary<Hotkey, string>();
        CheckHotkey(normalized.StartStopHotkey, "Start / stop", seen, errors);
        CheckHotkey(normalized.PauseResumeHotkey, "Pause / resume", seen, errors);
        CheckHotkey(normalized.OpenSettingsHotkey, "Open settings", seen, errors);

        return errors.Count == 0;
    }

    private static void CheckHotkey(Hotkey hotkey, string label, Dictionary<Hotkey, string> seen, List<string> errors)
    {
        hotkey.Key ??= "";
        hotkey.Key = hotkey.Key.Trim();
        if (hotkey.Key.Length == 0) return;
        if (!hotkey.IsSet)
        {
            errors.Add($"The {label} shortcut is not a valid key. Choose a letter, digit, F-key or arrow/navigation key.");
            return;
        }
        if (!hotkey.Ctrl && !hotkey.Alt && !hotkey.Shift)
        {
            errors.Add($"The {label} shortcut needs Ctrl, Alt or Shift (for example, Ctrl + Alt + R).");
            return;
        }
        if (seen.TryGetValue(hotkey, out string? other))
        {
            errors.Add($"\"{hotkey}\" is assigned to both {other} and {label}. Use a different combination for one of them.");
            return;
        }
        seen[hotkey] = label;
    }
}
