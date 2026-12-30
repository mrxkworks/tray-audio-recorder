using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Forms;

namespace TrayAudioRecorder;

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public string ConfigDirectory { get; }
    public string SettingsPath => Path.Combine(ConfigDirectory, "settings.json");
    public bool SettingsFileExists => File.Exists(SettingsPath);

    public SettingsStore(string? configDirectory = null)
    {
        ConfigDirectory = configDirectory ?? DefaultConfigDirectory;
    }

    /// <summary>
    /// %APPDATA%\TrayAudioRecorder by default. TRAY_AUDIO_RECORDER_CONFIG_DIR can redirect it
    /// (used by the smoke tests to keep their settings separate from the real app's settings).
    /// </summary>
    public static string DefaultConfigDirectory
    {
        get
        {
            string? overridden = Environment.GetEnvironmentVariable("TRAY_AUDIO_RECORDER_CONFIG_DIR");
            if (!string.IsNullOrWhiteSpace(overridden)) return Path.GetFullPath(overridden.Trim());
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TrayAudioRecorder");
        }
    }

    public AppSettings Load(out string? warning)
    {
        warning = null;
        if (!File.Exists(SettingsPath))
        {
            var fresh = new AppSettings();
            fresh.Normalize();
            return fresh;
        }

        try
        {
            string json = File.ReadAllText(SettingsPath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            settings.Normalize();
            return settings;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
                                       or NotSupportedException)
        {
            string backup = Path.Combine(
                ConfigDirectory,
                $"settings.broken-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            try
            {
                File.Copy(SettingsPath, backup, overwrite: true);
                warning = $"The settings file could not be read, so defaults were loaded. The old file was kept as {Path.GetFileName(backup)}. ({ex.Message})";
            }
            catch
            {
                warning = $"The settings file could not be read, so defaults were loaded. ({ex.Message})";
            }
            ErrorLog.Write(ex, ConfigDirectory);
            var fresh = new AppSettings();
            fresh.Normalize();
            return fresh;
        }
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(ConfigDirectory);
        string json = JsonSerializer.Serialize(settings, JsonOptions);
        string temp = SettingsPath + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, SettingsPath, overwrite: true);
    }
}

public static class ErrorLog
{
    public static void Write(Exception ex, string? configDirectory = null)
    {
        try
        {
            string dir = configDirectory ?? SettingsStore.DefaultConfigDirectory;
            Directory.CreateDirectory(dir);
            string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {ex}{Environment.NewLine}{Environment.NewLine}";
            File.AppendAllText(Path.Combine(dir, "error.log"), line);
        }
        catch
        {
            // Logging must never bring the app down.
        }
    }
}

public static class StartupManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "TrayAudioRecorder";

    public static void SetEnabled(bool enabled)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
            ?? throw new InvalidOperationException("The Windows startup registry key could not be opened.");
        if (enabled)
        {
            string command = BuildStartupCommand();
            key.SetValue(ValueName, command, Microsoft.Win32.RegistryValueKind.String);
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }

    private static string BuildStartupCommand()
    {
        string exe = Environment.ProcessPath ?? Application.ExecutablePath;
        if (string.Equals(Path.GetFileNameWithoutExtension(exe), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            // "dotnet TrayAudioRecorder.dll" (development launches): point the startup entry at the dll.
            string dll = Path.Combine(AppContext.BaseDirectory, "TrayAudioRecorder.dll");
            return $"\"{exe}\" \"{dll}\" --tray";
        }
        return $"\"{exe}\" --tray";
    }
}
