using NAudio.CoreAudioApi;

namespace TrayAudioRecorder;

public sealed record AudioDeviceInfo(string Id, string Name, bool IsDefault);

public static class AudioDeviceCatalog
{
    /// <summary>Lists active Windows playback (render) endpoints. Never throws for "no devices".</summary>
    public static List<AudioDeviceInfo> GetOutputDevices()
    {
        var result = new List<AudioDeviceInfo>();
        string? defaultId = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            try
            {
                using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                defaultId = defaultDevice.ID;
            }
            catch
            {
                // No default output device; the list may still contain something usable.
            }

            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    string name;
                    try { name = device.FriendlyName?.Trim() ?? ""; }
                    catch { name = ""; }
                    if (name.Length == 0) name = "Output device";
                    result.Add(new AudioDeviceInfo(device.ID, name, device.ID == defaultId));
                }
            }
        }
        catch
        {
            // The caller can show "no output devices found". Returning whatever was collected is fine.
        }
        return result;
    }
}
