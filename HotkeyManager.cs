using System.ComponentModel;
using System.Runtime.InteropServices;

namespace TrayAudioRecorder;

public enum HotkeyAction
{
    ToggleRecording,
    TogglePause,
    OpenSettings,
}

public readonly record struct HotkeyBinding(HotkeyAction Action, Hotkey Hotkey);

/// <summary>
/// Owns a message-only window and registers the global hotkeys. The owning thread must pump
/// messages (the WinForms UI thread does).
/// </summary>
public sealed class HotkeyManager : NativeWindow, IDisposable
{
    private const int FirstHotkeyId = 0x5100;

    private readonly Dictionary<int, HotkeyAction> _idToAction = new();
    private List<HotkeyBinding> _registered = new();
    private bool _disposed;

    /// <summary>True after a successful Apply (even if zero shortcuts are configured).</summary>
    public bool IsActive { get; private set; }

    /// <summary>Raised on the UI thread when one of our registered shortcuts is pressed.</summary>
    public event Action<HotkeyAction>? Pressed;

    public HotkeyManager()
    {
        CreateHandle(new CreateParams { Parent = new IntPtr(-3) });
    }

    public static string ActionLabel(HotkeyAction action) => action switch
    {
        HotkeyAction.ToggleRecording => "Start / stop recording",
        HotkeyAction.TogglePause => "Pause / resume",
        HotkeyAction.OpenSettings => "Open settings",
        _ => action.ToString(),
    };

    public static List<HotkeyBinding> BindingsFor(AppSettings settings) => new()
    {
        new HotkeyBinding(HotkeyAction.ToggleRecording, settings.StartStopHotkey),
        new HotkeyBinding(HotkeyAction.TogglePause, settings.PauseResumeHotkey),
        new HotkeyBinding(HotkeyAction.OpenSettings, settings.OpenSettingsHotkey),
    };

    /// <summary>
    /// Replaces the active shortcut set. All-or-nothing: on any failure the previous set is restored
    /// and the returned list explains what went wrong.
    /// </summary>
    public List<string> Apply(IEnumerable<HotkeyBinding> bindings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var previous = new List<HotkeyBinding>(_registered);
        bool wasActive = IsActive;
        var desired = new List<HotkeyBinding>();
        var errors = new List<string>();

        foreach (var binding in bindings)
        {
            var hotkey = binding.Hotkey;
            if (hotkey is null || !hotkey.IsSet) continue;

            if (!hotkey.Ctrl && !hotkey.Alt && !hotkey.Shift)
            {
                errors.Add($"\"{hotkey}\" for {ActionLabel(binding.Action)} needs Ctrl, Alt or Shift.");
                continue;
            }

            var duplicate = desired.FirstOrDefault(b => b.Hotkey.Equals(hotkey));
            if (duplicate.Hotkey is not null)
            {
                errors.Add(
                    $"\"{hotkey}\" is assigned to both {ActionLabel(duplicate.Action)} and {ActionLabel(binding.Action)}.");
                continue;
            }
            desired.Add(binding);
        }

        if (errors.Count > 0) return errors;

        UnregisterAllCore();

        if (!TryRegisterList(desired, errors))
        {
            UnregisterAllCore();
            if (wasActive && previous.Count > 0)
            {
                var restoreErrors = new List<string>();
                if (!TryRegisterList(previous, restoreErrors))
                {
                    // The old set could not be restored (rare); leave nothing registered.
                    UnregisterAllCore();
                    IsActive = false;
                }
                else
                {
                    _registered = previous;
                }
            }
            else
            {
                IsActive = wasActive;
            }
            return errors;
        }

        _registered = desired;
        IsActive = true;
        return errors;
    }

    /// <summary>Unregisters every shortcut. IsActive becomes false.</summary>
    public void UnregisterAll()
    {
        if (_disposed) return;
        UnregisterAllCore();
        _registered = new List<HotkeyBinding>();
        IsActive = false;
    }

    private bool TryRegisterList(List<HotkeyBinding> bindings, List<string> errors)
    {
        var mapping = new Dictionary<int, HotkeyAction>();
        try
        {
            for (int i = 0; i < bindings.Count; i++)
            {
                var binding = bindings[i];
                if (!binding.Hotkey.TryGetKey(out var key))
                {
                    errors.Add($"\"{binding.Hotkey}\" is not a supported key.");
                    continue;
                }

                int id = FirstHotkeyId + i;
                uint flags = binding.Hotkey.ModifierFlags() | NativeMethods.MOD_NOREPEAT;
                if (!NativeMethods.RegisterHotKey(Handle, id, flags, (uint)key))
                {
                    int code = Marshal.GetLastWin32Error();
                    string reason = code != 0
                        ? new Win32Exception(code).Message
                        : "the combination is not available";
                    errors.Add(
                        $"\"{binding.Hotkey}\" for {ActionLabel(binding.Action)} could not be registered ({reason}). " +
                        "Another application may already be using it — choose a different combination.");
                    continue;
                }
                mapping[id] = binding.Action;
            }
        }
        catch
        {
            // Should not happen, but never leave a half-registered set behind.
            foreach (int id in mapping.Keys) NativeMethods.UnregisterHotKey(Handle, id);
            throw;
        }

        if (errors.Count > 0)
        {
            foreach (int id in mapping.Keys) NativeMethods.UnregisterHotKey(Handle, id);
            return false;
        }

        _idToAction.Clear();
        foreach (var pair in mapping) _idToAction[pair.Key] = pair.Value;
        return true;
    }

    private void UnregisterAllCore()
    {
        foreach (int id in _idToAction.Keys)
        {
            NativeMethods.UnregisterHotKey(Handle, id);
        }
        _idToAction.Clear();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == NativeMethods.WM_HOTKEY)
        {
            int id = m.WParam.ToInt32();
            if (_idToAction.TryGetValue(id, out var action))
            {
                Pressed?.Invoke(action);
                return;
            }
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (_disposed) return;
        UnregisterAllCore();
        _registered = new List<HotkeyBinding>();
        IsActive = false;
        _disposed = true;
        if (Handle != IntPtr.Zero) DestroyHandle();
    }
}
