# Tray Audio Recorder

A small Windows tray app that records **what your PC is playing** — speakers, headphones, game audio, music, videos. It records the Windows output mix only and never opens a microphone.

The ready-to-run build is attached to [GitHub Releases](https://github.com/mrxkworks/tray-audio-recorder/releases/latest) as `TrayAudioRecorder-1.1.0.exe`: one self-contained x64 executable (~50 MB), no installer and no administrator rights required. The prebuilt executable is not stored in the git repository; build scripts write local output under `dist/`, which is ignored by git.

![Settings window](docs/screenshots/settings.png)

## Run it

1. Download `TrayAudioRecorder-1.1.0.exe` from [Releases](https://github.com/mrxkworks/tray-audio-recorder/releases/latest) and start it.
2. It opens **no window** — look for the blue speaker icon in the notification area. Windows may put new icons in the hidden-icons chevron (`^`); drag it onto the taskbar if you want it always visible.
3. **Left-click the tray icon** to open Settings. **Right-click** it for the menu.

The executable is unsigned (there is no code-signing certificate), so Windows SmartScreen may show "Windows protected your PC". Choose **More info → Run anyway** if you trust this build.

## Everyday use

| Action | Default shortcut |
|---|---|
| Start / stop recording | `Ctrl + Alt + R` |
| Pause / resume recording | `Ctrl + Alt + P` |
| Open Settings | `Ctrl + Alt + S` |

The tray menu has the same commands plus **Open recordings folder** and **Exit**. Exiting during a recording asks first, then stops and saves the file. While an MP3 is being encoded the tray icon turns violet and the menu shows **Saving MP3…**; Exit asks you to wait for it to finish.

While recording, a small topmost bar appears in the bottom-right corner of the active screen:

![Recording bar](docs/screenshots/recording-bar.png)

It shows the elapsed recorded time, output level and state. **Pause/Resume** and **Stop** work with the mouse; drag the bar by its background to move it. It does not take focus when it appears, so starting a recording with a hotkey does not pull you out of a game. Turn it off in Settings if you want tray-only operation.

Recordings are normal `.wav` or `.mp3` files named `<prefix>_<date>_<time>` with the matching extension, e.g. `recording_2026-12-30_14-05-09.wav` or `recording_2026-12-30_14-05-09.mp3`.

With **WAV** selected, a take is first written to `<name>.wav.partial` and renamed to `<name>.wav` only after it is finalized. With **MP3** selected, the capture is first written to a temporary `<name>.mp3.partial.wav`, then encoded to `<name>.mp3` with Windows' built-in Media Foundation encoder; only after that succeeds does the `.mp3` appear and the temporary WAV get deleted. A `.encoding.mp3` file exists only while the encoder is writing it. If the app, the machine, or Windows shuts down mid-take or mid-encode, a partial/temp file can remain and that take is not a finished recording.

## Settings

The Settings window is opened by left-clicking the tray icon. Changes take effect when you press **Save**; closing with **Cancel** or the title-bar X discards them.

### Shortcuts

Click a shortcut box, then press the new combination. **Backspace** or **Delete** clears the shortcut. Shortcuts need at least one of `Ctrl`, `Alt` or `Shift`, plus a letter, digit, `F1`–`F24`, arrow, `Home`, `End`, `Page Up`, `Page Down`, `Insert` or numeric-keypad digit. The Windows key is not supported.

If a shortcut is already owned by another app, or two actions use the same combination, Settings explains the conflict and does not save. Clearing a shortcut is allowed — the tray menu always works. Global shortcuts are temporarily unregistered while the Settings window is open, so pressing an existing shortcut inside a capture box records it instead of triggering it.

### Output

- **Output folder** — chosen with Browse or typed in. The folder is created if necessary.
- **File name prefix** — defaults to `recording`. Invalid filename characters, trailing dots/spaces and empty prefixes are rejected.

### Audio

- **Audio source** — *Default output device (Windows default)*, or one specific playback device. **Refresh** rescans active devices. The source is resolved when recording starts; switching the Windows default device in the middle of a take does not move that take to the new device. If a chosen device is unplugged, starting fails with a message and the previous take is left untouched.
- **Format** — **WAV**: 16-bit PCM (default, most compatible), 24-bit PCM, or 32-bit float. **MP3**: 128, 192 (recommended), 256 or 320 kbps. WAV sample rate and channel count follow the output device's mix format (commonly 44.1 or 48 kHz stereo).
- **MP3 details** — MP3 takes are recorded as a 16-bit PCM WAV at the device's sample rate, then encoded after you stop. The intermediate WAV is 16-bit PCM even if the WAV-format setting is 24-bit or float. Because MP3 is limited to mono/stereo, a multichannel (surround) device is downmixed to stereo (front left/right at unity, center/surrounds at −3 dB, LFE at −6 dB). MP3 export needs a device mix rate of 32, 44.1 or 48 kHz; devices at other rates (e.g. 96 kHz) can still record WAV, and starting an MP3 take reports a clear error instead. Encoding usually takes a fraction of the take length; the tray shows **Saving MP3…** until the `.mp3` is ready.
- **Stop after silence** — in seconds; `0` disables it. When set, recording stops after that many seconds without a sample above about −60 dBFS. If *nothing* was heard during the whole take, the empty take is discarded instead of being saved. Leading/trailing silence is not trimmed from takes that do contain sound.

### Behaviour

- **Show a notification when recording starts or stops** — tray balloon/toast for start, save, auto-stop discard, and errors. Errors are always reported.
- **Show the small recording bar while recording** — the dark bar shown above. Off means the app stays completely in the tray.
- **Start recording when the app launches** — useful with the next option.
- **Start Tray Audio Recorder with Windows (in the tray)** — writes a per-user `HKCU\...\Run` entry named `TrayAudioRecorder` pointing at this executable. No admin rights are needed. Enable it after moving the exe to its final folder.

## Files and data

| What | Where |
|---|---|
| Default recordings | `%USERPROFILE%\Music\Tray Audio Recorder` |
| Settings | `%APPDATA%\TrayAudioRecorder\settings.json` |
| Crash/error log | `%APPDATA%\TrayAudioRecorder\error.log` |
| A settings file that could not be parsed | kept as `%APPDATA%\TrayAudioRecorder\settings.broken-<date>.json` |

Settings are human-readable JSON and are written atomically (temporary file then rename). A corrupt settings file is backed up and defaults are loaded with a warning. There are no network calls and no telemetry; audio never leaves the machine.

## Good to know / limits

- It records **system playback output**, not a microphone. Per-application audio (for example "only Chrome") is not supported yet — all apps playing on the selected output are mixed into the same take.
- Windows has no "audio is silent" event for loopback, so a manual recording with auto-stop off can contain silence at the start/end. Auto-stop is the built-in way to avoid long silent tails.
- DRM-protected audio may arrive as silence. Apps holding the device in exclusive mode can stop loopback capture from hearing them.
- A single take uses one standard WAV (directly for WAV output, or as the temporary capture for MP3) and is limited to about 4 GB — roughly 6 hours at 44.1 kHz stereo 16-bit, less for 24-bit/float or higher sample rates. The finished MP3 is much smaller. Long-haul recording is better split into multiple takes.
- MP3 encoding uses Windows Media Foundation, which is present on normal Windows 10/11 installations; Windows "N" editions need the Media Feature Pack. On a take that produced sound, an MP3 encoder failure is reported and the incomplete MP3 is not passed off as finished.
- Device changes/unplugging during a take ends it; whatever was captured is saved if possible and the problem is reported.
- The app is single-instance per Windows session. Launching it again brings the existing instance's Settings window up. Launch with `--settings` to open Settings immediately, or `--tray` for tray-only (the startup entry uses `--tray`).
- `TRAY_AUDIO_RECORDER_CONFIG_DIR` can redirect the settings/log folder, and `TRAY_AUDIO_RECORDER_INSTANCE_ID` gives a test copy its own single-instance mutex/event so it can run alongside the real tray copy. Both are intended for the tests/build smoke runs.

## Build from source

Requires Windows 10/11 x64 and the .NET 10 SDK.

```powershell
# quick debug build
dotnet build Tools\TrayAudioRecorder\TrayAudioRecorder.csproj -c Debug

# publish the standalone single-file exe to Tools\TrayAudioRecorder\dist
powershell -ExecutionPolicy Bypass -File Tools\TrayAudioRecorder\build.ps1
```

The app is C# WinForms (.NET 10) and uses [NAudio](https://github.com/naudio/NAudio) 2.2.1 for WASAPI loopback capture and WAV writing, plus Windows Media Foundation (through NAudio's `MediaFoundationEncoder`) for MP3 encoding. No extra codec binary is shipped and no UI designer files are involved; all controls are created in code.

### Tests

```powershell
powershell -ExecutionPolicy Bypass -File Tools\TrayAudioRecorder\test.ps1
```

This runs two smoke harnesses in [tests/RecorderSmoke](tests/RecorderSmoke):

1. **Core harness** — hotkey parsing/registration (including key conflicts and synthetic key delivery), settings validation/round-trip/corrupt-file recovery, real output capture for 16-bit / 24-bit / float WAV, MP3 at 128/192/256/320 kbps (file header, duration, decoded tone peak and size, with no temp files left), pause/resume, silence auto-stop for both WAV and MP3, and missing-device errors.
2. **UI/tray harness** — runs the real application context and global hotkeys in a tray-only state (no visible windows), captures a real tone through hotkeys, pauses/resumes, stops, then renders the actual Settings and recording-bar forms off-screen and drives their controls: shortcut capture, duplicate rejection, save, selecting MP3 192 kbps and a new output prefix, and a new hotkey starting/stopping the next take, which is decoded back to confirm it is a playable MP3.

The harness uses an isolated config directory and temporary output folders. It plays a short, quiet sine tone through the default output for the capture checks and uses `Ctrl+Alt+Shift+F9/F10/F11/F8` as test shortcuts. Screenshots are written to [docs/screenshots](docs/screenshots).

## License

MIT © 2026 mrxkworks. See [LICENSE](LICENSE).

## Project layout

| File | Purpose |
|---|---|
| `Program.cs` | Entry point, single-instance mutex + signal, top-level error handling |
| `RecorderApplicationContext.cs` | Tray icon, context menu, recording commands, settings-form lifetime, shutdown |
| `AudioRecorderEngine.cs` | WASAPI loopback capture, format conversion/downmix, WAV finalization, background MP3 encoding, pause, auto-stop |
| `AudioDeviceCatalog.cs` | Lists active render endpoints |
| `HotkeyManager.cs` | `RegisterHotKey` via a message-only window; all-or-nothing shortcut set replacement |
| `SettingsForm.cs` | The Settings window and its validation/save flow |
| `RecordingBarForm.cs` | The small topmost recording bar |
| `VisualControls.cs` | Hotkey capture box, level meter, status dot, bordered card panel |
| `TrayIconFactory.cs` | Draws the tray/window icons in each state |
| `AppSettings.cs` / `SettingsStore.cs` | Settings model, validation, JSON persistence, startup registry entry |
| `assets/app.ico` | Multi-size application icon |
