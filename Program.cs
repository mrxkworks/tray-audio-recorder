using System.Windows.Forms;

namespace TrayAudioRecorder;

internal static class Program
{
    private const string MutexName = @"Local\TrayAudioRecorder.SingleInstance";
    private const string ShowSettingsEventName = @"Local\TrayAudioRecorder.ShowSettings";

    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        // Tests (and side-by-side smoke runs) can isolate the single-instance handshake with an ID.
        string suffix = InstanceSuffix();
        string showEventName = ShowSettingsEventName + suffix;
        using var mutex = new Mutex(initiallyOwned: true, MutexName + suffix, out bool createdNew);
        if (!createdNew)
        {
            // Already running: ask the first instance to bring up Settings, then leave.
            try
            {
                using var signal = EventWaitHandle.OpenExisting(showEventName);
                signal.Set();
            }
            catch
            {
                // The first instance may be starting up or shutting down; nothing else to do.
            }
            return;
        }

        using var showSettingsSignal = new EventWaitHandle(
            initialState: false,
            EventResetMode.AutoReset,
            showEventName);

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            ErrorLog.Write(e.Exception);
            MessageBox.Show(
                "Something went wrong:\n\n" + e.Exception.Message +
                "\n\nThe details were written to the app's error.log.",
                "Tray Audio Recorder",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) ErrorLog.Write(ex);
        };

        try
        {
            using var context = new RecorderApplicationContext(args, showSettingsSignal);
            Application.Run(context);
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
            MessageBox.Show(
                "Tray Audio Recorder could not start:\n\n" + ex.Message,
                "Tray Audio Recorder",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

    private static string InstanceSuffix()
    {
        string? raw = Environment.GetEnvironmentVariable("TRAY_AUDIO_RECORDER_INSTANCE_ID");
        if (string.IsNullOrWhiteSpace(raw)) return "";
        char[] chars = raw.Trim().Where(char.IsLetterOrDigit).Take(24).ToArray();
        return chars.Length == 0 ? "" : "." + new string(chars);
    }
}
