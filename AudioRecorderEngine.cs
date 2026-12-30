using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace TrayAudioRecorder;

public enum RecorderState
{
    Idle,
    Recording,
    Paused,
    Encoding,
}

public sealed class RecorderException : Exception
{
    public RecorderException(string message) : base(message) { }
    public RecorderException(string message, Exception inner) : base(message, inner) { }
}

public sealed class RecordingStoppedEventArgs : EventArgs
{
    public RecordingStoppedEventArgs(
        string? filePath,
        TimeSpan duration,
        Exception? error,
        bool discardedForSilence,
        int silenceTimeoutSeconds)
    {
        FilePath = filePath;
        Duration = duration;
        Error = error;
        DiscardedForSilence = discardedForSilence;
        SilenceTimeoutSeconds = silenceTimeoutSeconds;
    }

    /// <summary>The finished .wav or .mp3 file, or null when nothing was saved.</summary>
    public string? FilePath { get; }
    public TimeSpan Duration { get; }
    public Exception? Error { get; }
    public bool DiscardedForSilence { get; }
    public int SilenceTimeoutSeconds { get; }
}

/// <summary>
/// Records the Windows output mix through WASAPI loopback. One recording at a time; the audio data
/// callback runs on NAudio's capture thread, everything else is driven from the UI thread.
/// </summary>
public sealed class AudioRecorderEngine : IDisposable
{
    // About -60 dBFS: ignores tiny noise/hum from an active output device but still counts quiet
    // passages as sound. Auto-stop only triggers after this many seconds below the threshold.
    private const float SilencePeakThreshold = 0.001f;
    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");

    private readonly object _gate = new();
    private readonly System.Threading.Timer _silenceTimer;

    private WasapiLoopbackCapture? _capture;
    private MMDevice? _device;
    private WaveFileWriter? _writer;
    private WaveFormat? _inputFormat;
    private WaveFormat? _outputFormat;
    private WavEncoding _wavEncoding;
    private RecordingFileFormat _outputKind;
    private int _mp3BitrateKbps;
    private string? _plannedPath;
    private string? _partialPath;
    private RecorderState _state = RecorderState.Idle;
    private long _dataBytes;
    private float _peakSinceRead;
    private float _peakSinceStart;
    private float _silencePeakSinceStart;
    private DateTime _lastSoundUtc;
    private bool _stopRequested;
    private bool _autoStopForSilence;
    private int _silenceTimeoutSeconds;
    private Exception? _writeError;
    private byte[] _convertBuffer = Array.Empty<byte>();
    private bool _disposed;

    public AudioRecorderEngine()
    {
        _silenceTimer = new System.Threading.Timer(OnSilenceTimer, null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Raised on a background thread after the file has been finalized.</summary>
    public event EventHandler<RecordingStoppedEventArgs>? RecordingStopped;

    public RecorderState State
    {
        get { lock (_gate) return _state; }
    }

    public TimeSpan RecordedDuration
    {
        get
        {
            lock (_gate)
            {
                if (_outputFormat is null || _outputFormat.AverageBytesPerSecond <= 0) return TimeSpan.Zero;
                return TimeSpan.FromSeconds(_dataBytes / (double)_outputFormat.AverageBytesPerSecond);
            }
        }
    }

    /// <summary>Returns the highest absolute sample seen since the previous call (0..1+).</summary>
    public float ConsumePeak()
    {
        lock (_gate)
        {
            float peak = _peakSinceRead;
            _peakSinceRead = 0f;
            return peak;
        }
    }

    public void Start(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state != RecorderState.Idle)
                throw new InvalidOperationException("A recording is already in progress.");
        }

        MMDevice? device = null;
        WasapiLoopbackCapture? capture = null;
        WaveFileWriter? writer = null;
        WaveFormat? inputFormat = null;
        WaveFormat? outputFormat = null;
        string? plannedPath = null;
        string? partialPath = null;
        bool assigned = false;

        try
        {
            Directory.CreateDirectory(settings.OutputDirectory);

            using (var enumerator = new MMDeviceEnumerator())
            {
                device = ResolveDevice(enumerator, settings);
            }

            capture = new WasapiLoopbackCapture(device);
            inputFormat = capture.WaveFormat;
            if (!IsSupportedInputFormat(inputFormat))
                throw new RecorderException(
                    $"The output device uses an audio format this recorder does not support ({DescribeFormat(inputFormat)}). " +
                    "Choose a different output device in Settings.");

            bool mp3Output = settings.OutputFormat == RecordingFileFormat.Mp3;
            if (mp3Output && !IsMp3CompatibleRate(inputFormat.SampleRate))
            {
                throw new RecorderException(
                    $"MP3 export supports output devices running at 32, 44.1 or 48 kHz; this device is set to " +
                    $"{inputFormat.SampleRate} Hz. Choose WAV or change the device format in Windows sound settings.");
            }

            // MP3 is encoded from a 16-bit PCM WAV. MP3 only supports mono/stereo, so surround
            // output is downmixed to stereo while recording the intermediate WAV.
            WavEncoding captureEncoding = mp3Output ? WavEncoding.Pcm16 : settings.WavEncoding;
            int outputChannels = mp3Output ? Math.Min(inputFormat.Channels, 2) : inputFormat.Channels;
            outputFormat = CreateOutputFormat(captureEncoding, inputFormat.SampleRate, outputChannels);
            plannedPath = BuildUniqueFilePath(
                settings.OutputDirectory,
                MakeSafePrefix(settings.FileNamePrefix),
                DateTime.Now,
                mp3Output ? ".mp3" : ".wav");
            partialPath = mp3Output ? plannedPath + ".partial.wav" : plannedPath + ".partial";
            writer = new WaveFileWriter(partialPath, outputFormat);

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_state != RecorderState.Idle)
                    throw new InvalidOperationException("A recording is already in progress.");

                _capture = capture;
                _device = device;
                _writer = writer;
                _inputFormat = inputFormat;
                _outputFormat = outputFormat;
                _wavEncoding = captureEncoding;
                _outputKind = settings.OutputFormat;
                _mp3BitrateKbps = settings.Mp3BitrateKbps;
                _plannedPath = plannedPath;
                _partialPath = partialPath;
                _dataBytes = 0;
                _peakSinceRead = 0f;
                _peakSinceStart = 0f;
                _silencePeakSinceStart = 0f;
                _lastSoundUtc = DateTime.UtcNow;
                _stopRequested = false;
                _autoStopForSilence = false;
                _silenceTimeoutSeconds = settings.SilenceAutoStopSeconds;
                _writeError = null;
                _convertBuffer = Array.Empty<byte>();
                _state = RecorderState.Recording;
                assigned = true;
            }

            capture.DataAvailable += OnDataAvailable;
            capture.RecordingStopped += OnRecordingStopped;
            capture.StartRecording();
            _silenceTimer.Change(250, 250);
        }
        catch (Exception ex)
        {
            if (assigned)
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_capture, capture))
                    {
                        _state = RecorderState.Idle;
                        _capture = null;
                        _device = null;
                        _writer = null;
                        _inputFormat = null;
                        _outputFormat = null;
                        _outputKind = RecordingFileFormat.Wav;
                        _mp3BitrateKbps = 0;
                        _plannedPath = null;
                        _partialPath = null;
                        _dataBytes = 0;
                        _peakSinceRead = 0f;
                        _peakSinceStart = 0f;
                    }
                }
            }

            if (capture != null)
            {
                try { capture.DataAvailable -= OnDataAvailable; } catch { /* ignore */ }
                try { capture.RecordingStopped -= OnRecordingStopped; } catch { /* ignore */ }
                try { capture.Dispose(); } catch { /* ignore */ }
            }
            try { writer?.Dispose(); } catch { /* ignore */ }
            TryDelete(partialPath);
            try { device?.Dispose(); } catch { /* ignore */ }

            if (ex is RecorderException) throw;
            throw new RecorderException("Could not start recording: " + FriendlyIoMessage(ex), ex);
        }
    }

    /// <summary>Stops the active recording. The file is finalized when RecordingStopped fires.</summary>
    public void Stop() => StopInternal(autoStopForSilence: false);

    public void Pause()
    {
        lock (_gate)
        {
            if (_state == RecorderState.Recording)
            {
                _state = RecorderState.Paused;
                _peakSinceRead = 0f;
            }
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (_state == RecorderState.Paused)
            {
                _state = RecorderState.Recording;
                _lastSoundUtc = DateTime.UtcNow;
            }
        }
    }

    /// <summary>Waits for capture to finish and for any MP3 encoding/rename to complete.</summary>
    public bool WaitForIdle(TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            lock (_gate)
            {
                if (_state == RecorderState.Idle) return true;
            }
            if (watch.Elapsed >= timeout) return false;
            Thread.Sleep(10);
        }
    }

    private void StopInternal(bool autoStopForSilence)
    {
        WasapiLoopbackCapture? capture;
        lock (_gate)
        {
            if (_state is not (RecorderState.Recording or RecorderState.Paused) || _capture is null) return;
            _stopRequested = true;
            if (autoStopForSilence) _autoStopForSilence = true;
            capture = _capture;
        }

        try
        {
            capture.StopRecording();
        }
        catch (Exception ex)
        {
            // Do not leave the engine stuck in Recording if NAudio refuses to stop.
            OnRecordingStopped(capture, new StoppedEventArgs(ex));
        }
    }

    private void OnSilenceTimer(object? state)
    {
        bool shouldStop = false;
        lock (_gate)
        {
            if (_state == RecorderState.Recording
                && !_stopRequested
                && !_autoStopForSilence
                && _silenceTimeoutSeconds > 0
                && (DateTime.UtcNow - _lastSoundUtc).TotalSeconds >= _silenceTimeoutSeconds)
            {
                shouldStop = true;
            }
        }
        if (shouldStop) StopInternal(autoStopForSilence: true);
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        Exception? failure = null;
        lock (_gate)
        {
            if (_state != RecorderState.Recording || _writer is null || _outputFormat is null
                || _inputFormat is null || _writeError is not null)
            {
                return;
            }

            try
            {
                if (e.BytesRecorded <= 0) return;
                int frames = e.BytesRecorded / _inputFormat.BlockAlign;
                if (frames <= 0) return;

                float peak = ConvertAndWrite(
                    e.Buffer,
                    e.BytesRecorded,
                    _inputFormat,
                    _outputFormat,
                    _wavEncoding,
                    ref _convertBuffer,
                    _writer);

                _dataBytes += (long)frames * _outputFormat.BlockAlign;
                if (peak > _peakSinceRead) _peakSinceRead = peak;
                if (peak > _peakSinceStart) _peakSinceStart = peak;
                if (peak > SilencePeakThreshold) _lastSoundUtc = DateTime.UtcNow;
                _silencePeakSinceStart = Math.Max(_silencePeakSinceStart, peak);
            }
            catch (Exception ex)
            {
                _writeError = new RecorderException("Could not write the recording to disk: " + ex.Message, ex);
                failure = _writeError;
            }
        }

        if (failure != null) StopInternal(autoStopForSilence: false);
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        string? finalPath = null;
        Exception? error = null;
        bool discarded = false;
        int silenceTimeoutSeconds = 0;
        double durationSeconds = 0;
        WasapiLoopbackCapture? captureToDispose;
        MMDevice? deviceToDispose;
        string? mp3WavPath = null;
        string? mp3PlannedPath = null;
        int mp3BitrateKbps = 0;
        Exception? mp3HandoffError = null;
        bool encodeMp3 = false;

        lock (_gate)
        {
            if (_state == RecorderState.Idle || !ReferenceEquals(sender, _capture)) return;

            captureToDispose = _capture;
            deviceToDispose = _device;
            silenceTimeoutSeconds = _silenceTimeoutSeconds;
            Exception? captureError = e.Exception;
            if (_writeError != null) captureError ??= _writeError;
            if (captureError is null && !_stopRequested)
            {
                captureError = new RecorderException(
                    "Recording stopped unexpectedly. The output device may have been disconnected or changed.");
            }

            try { _writer?.Dispose(); }
            catch (Exception ex)
            {
                _writeError ??= new RecorderException("Could not finish writing the recording: " + ex.Message, ex);
                captureError ??= _writeError;
            }
            _writer = null;

            if (_outputFormat is not null && _outputFormat.AverageBytesPerSecond > 0)
                durationSeconds = _dataBytes / (double)_outputFormat.AverageBytesPerSecond;

            bool completelySilent = _silencePeakSinceStart <= SilencePeakThreshold;
            discarded = _autoStopForSilence && completelySilent;
            bool canSave = _writeError is null && !discarded && _partialPath is not null && _plannedPath is not null;
            bool wantsMp3 = _outputKind == RecordingFileFormat.Mp3;
            encodeMp3 = canSave && wantsMp3;

            if (encodeMp3)
            {
                // The capture side is done; the WAV temp file is now the encoder's input. The state
                // stays non-idle (Encoding) until the background encode and rename finish.
                mp3WavPath = _partialPath;
                mp3PlannedPath = _plannedPath;
                mp3BitrateKbps = _mp3BitrateKbps;
                mp3HandoffError = captureError;
            }
            else if (canSave)
            {
                try
                {
                    finalPath = MoveToUniquePath(_partialPath!, _plannedPath!);
                }
                catch (Exception ex)
                {
                    captureError ??= new RecorderException("The recording could not be saved: " + ex.Message, ex);
                    TryDelete(_partialPath);
                }
            }
            else
            {
                TryDelete(_partialPath);
            }

            error = captureError;

            _capture = null;
            _device = null;
            _inputFormat = null;
            _outputFormat = null;
            _outputKind = RecordingFileFormat.Wav;
            _mp3BitrateKbps = 0;
            _plannedPath = null;
            _partialPath = null;
            _dataBytes = 0;
            _peakSinceRead = 0f;
            _peakSinceStart = 0f;
            _silencePeakSinceStart = 0f;
            _stopRequested = false;
            _autoStopForSilence = false;
            _silenceTimeoutSeconds = 0;
            _writeError = null;
            _convertBuffer = Array.Empty<byte>();
            _state = encodeMp3 ? RecorderState.Encoding : RecorderState.Idle;
            try { _silenceTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch (ObjectDisposedException) { }
        }

        DisposeLater(captureToDispose, deviceToDispose);

        if (encodeMp3)
        {
            // The WAV file was finalized above. Encode it off the UI/capture threads; the final
            // RecordingStopped event (the one the app listens to) fires after the MP3 is ready.
            string wavPath = mp3WavPath!;
            string plannedPath = mp3PlannedPath!;
            Exception? handoffError = mp3HandoffError;
            double seconds = durationSeconds;
            int timeoutSeconds = silenceTimeoutSeconds;
            ThreadPool.QueueUserWorkItem(_ => EncodeMp3AndComplete(
                wavPath,
                plannedPath,
                mp3BitrateKbps,
                handoffError,
                TimeSpan.FromSeconds(seconds),
                timeoutSeconds));
            return;
        }

        RecordingStopped?.Invoke(
            this,
            new RecordingStoppedEventArgs(
                finalPath,
                TimeSpan.FromSeconds(durationSeconds),
                error,
                discarded,
                silenceTimeoutSeconds));
    }

    private void EncodeMp3AndComplete(
        string wavPath,
        string plannedPath,
        int bitrateKbps,
        Exception? captureError,
        TimeSpan duration,
        int silenceTimeoutSeconds)
    {
        string? finalPath = null;
        Exception? error = null;
        string encodedTempPath = plannedPath + ".encoding.mp3";
        try
        {
            TryDelete(encodedTempPath);
            using (var reader = new WaveFileReader(wavPath))
            {
                // Windows' built-in Media Foundation MP3 encoder. Input must be PCM; wavPath is a
                // 16-bit PCM file at 32/44.1/48 kHz with one or two channels.
                MediaFoundationEncoder.EncodeToMp3(reader, encodedTempPath, bitrateKbps * 1000);
            }

            var info = new FileInfo(encodedTempPath);
            if (!info.Exists || info.Length == 0)
                throw new IOException("The MP3 encoder did not produce an output file.");

            finalPath = MoveToUniquePath(encodedTempPath, plannedPath);
            error = captureError;
        }
        catch (Exception ex)
        {
            TryDelete(encodedTempPath);
            finalPath = null;
            error = captureError is null
                ? new RecorderException("Could not encode the recording as MP3: " + ex.Message, ex)
                : new RecorderException(captureError.Message + " The MP3 encode also failed: " + ex.Message, ex);
        }
        finally
        {
            TryDelete(wavPath);
        }

        lock (_gate)
        {
            _state = RecorderState.Idle;
        }

        RecordingStopped?.Invoke(
            this,
            new RecordingStoppedEventArgs(finalPath, duration, error, false, silenceTimeoutSeconds));
    }

    private static void DisposeLater(WasapiCapture? capture, MMDevice? device)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { capture?.Dispose(); } catch { /* ignore */ }
            try { device?.Dispose(); } catch { /* ignore */ }
        });
    }

    private static MMDevice ResolveDevice(MMDeviceEnumerator enumerator, AppSettings settings)
    {
        bool explicitDevice = !string.IsNullOrWhiteSpace(settings.AudioDeviceId);
        MMDevice? device = null;
        try
        {
            device = explicitDevice
                ? enumerator.GetDevice(settings.AudioDeviceId)
                : enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

            if (explicitDevice)
            {
                DeviceState deviceState;
                try { deviceState = device.State; }
                catch { deviceState = DeviceState.NotPresent; }
                if (deviceState != DeviceState.Active)
                {
                    device.Dispose();
                    throw new RecorderException(
                        $"The selected output device \"{DeviceDisplayName(settings)}\" is not available. " +
                        "Connect it or choose another output device in Settings.");
                }
            }
            return device;
        }
        catch (RecorderException)
        {
            throw;
        }
        catch (Exception ex)
        {
            try { device?.Dispose(); } catch { /* ignore */ }
            if (explicitDevice)
            {
                throw new RecorderException(
                    $"The selected output device \"{DeviceDisplayName(settings)}\" is not available. " +
                    "Connect it or choose another output device in Settings.", ex);
            }
            throw new RecorderException(
                "No active output (playback) device was found. Connect or enable speakers/headphones and try again.", ex);
        }
    }

    private static string DeviceDisplayName(AppSettings settings) =>
        string.IsNullOrWhiteSpace(settings.AudioDeviceName)
            ? "selected device"
            : settings.AudioDeviceName.Trim();

    private static bool IsMp3CompatibleRate(int sampleRate) => sampleRate is 32000 or 44100 or 48000;

    private static WaveFormat CreateOutputFormat(WavEncoding encoding, int sampleRate, int channels) => encoding switch
    {
        WavEncoding.Pcm16 => new WaveFormat(sampleRate, 16, channels),
        WavEncoding.Pcm24 => new WaveFormat(sampleRate, 24, channels),
        WavEncoding.Float32 => WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels),
        _ => throw new ArgumentOutOfRangeException(nameof(encoding)),
    };

    private static bool IsFloatFormat(WaveFormat format)
    {
        if (format.Encoding == WaveFormatEncoding.IeeeFloat) return true;
        return format is WaveFormatExtensible ext && ext.SubFormat == SubtypeIeeeFloat;
    }

    private static bool IsPcmFormat(WaveFormat format)
    {
        if (format.Encoding == WaveFormatEncoding.Pcm) return true;
        return format is WaveFormatExtensible ext && ext.SubFormat == SubtypePcm;
    }

    private static bool IsSupportedInputFormat(WaveFormat format)
    {
        if (format.Channels <= 0 || format.Channels > 16) return false;
        if (format.SampleRate < 8000 || format.SampleRate > 384000) return false;
        if (format.BlockAlign <= 0) return false;
        if (IsFloatFormat(format)) return format.BitsPerSample is 32 or 64;
        if (IsPcmFormat(format)) return format.BitsPerSample is 8 or 16 or 24 or 32;
        return false;
    }

    private static string DescribeFormat(WaveFormat format) =>
        $"{format.SampleRate} Hz, {format.BitsPerSample}-bit, {format.Channels} ch, {format.Encoding}";

    /// <summary>
    /// Converts a captured chunk from the device's mix format to the chosen WAV encoding and writes
    /// it. For MP3, the intermediate WAV is stereo (surround input is downmixed) or mono. Returns
    /// the peak absolute output sample in the chunk.
    /// </summary>
    private static float ConvertAndWrite(
        byte[] source,
        int bytesRecorded,
        WaveFormat input,
        WaveFormat output,
        WavEncoding outputEncoding,
        ref byte[] scratch,
        WaveFileWriter writer)
    {
        int frames = bytesRecorded / input.BlockAlign;
        if (frames <= 0) return 0f;

        int inputChannels = input.Channels;
        int outputChannels = output.Channels;
        int bytesPerSample = input.BitsPerSample / 8;
        bool isFloat = IsFloatFormat(input);
        int outputBytesPerSample = outputEncoding switch
        {
            WavEncoding.Pcm16 => 2,
            WavEncoding.Pcm24 => 3,
            _ => 4,
        };
        int outputBytes = frames * outputChannels * outputBytesPerSample;
        if (scratch.Length < outputBytes) scratch = new byte[outputBytes];

        int outPos = 0;
        float peak = 0f;
        for (int frame = 0; frame < frames; frame++)
        {
            int frameBase = frame * input.BlockAlign;
            if (inputChannels == outputChannels)
            {
                for (int channel = 0; channel < outputChannels; channel++)
                {
                    float value = DecodeFiniteSample(source, frameBase + channel * bytesPerSample, input.BitsPerSample, isFloat);
                    TrackPeak(ref peak, value);
                    WriteOutputSample(scratch, ref outPos, value, outputEncoding);
                }
            }
            else if (outputChannels == 2 && inputChannels > 2)
            {
                // MP3 is limited to stereo. Standard WAV channel order: FL, FR, FC, LFE, then
                // surrounds alternating left/right (BL, BR, SL, SR). Center and surrounds at -3 dB,
                // LFE at -6 dB; left/right are passed through at unity.
                float left = 0f;
                float right = 0f;
                for (int channel = 0; channel < inputChannels; channel++)
                {
                    float value = DecodeFiniteSample(source, frameBase + channel * bytesPerSample, input.BitsPerSample, isFloat);
                    switch (channel)
                    {
                        case 0:
                            left += value;
                            break;
                        case 1:
                            right += value;
                            break;
                        case 2:
                            left += value * 0.70710678f;
                            right += value * 0.70710678f;
                            break;
                        case 3:
                            left += value * 0.5f;
                            right += value * 0.5f;
                            break;
                        default:
                            if ((channel & 1) == 0) left += value * 0.70710678f;
                            else right += value * 0.70710678f;
                            break;
                    }
                }
                TrackPeak(ref peak, left);
                TrackPeak(ref peak, right);
                WriteOutputSample(scratch, ref outPos, left, outputEncoding);
                WriteOutputSample(scratch, ref outPos, right, outputEncoding);
            }
            else
            {
                // Mono downmix (not currently produced by WAV or MP3 formats, kept for completeness).
                float sum = 0f;
                for (int channel = 0; channel < inputChannels; channel++)
                    sum += DecodeFiniteSample(source, frameBase + channel * bytesPerSample, input.BitsPerSample, isFloat);
                float mono = sum / inputChannels;
                TrackPeak(ref peak, mono);
                WriteOutputSample(scratch, ref outPos, mono, outputEncoding);
            }
        }

        writer.Write(scratch, 0, outPos);
        return peak;
    }

    private static float DecodeFiniteSample(byte[] source, int pos, int bitsPerSample, bool isFloat)
    {
        float value = DecodeSample(source, pos, bitsPerSample, isFloat);
        return float.IsFinite(value) ? value : 0f;
    }

    private static void TrackPeak(ref float peak, float value)
    {
        float abs = value < 0f ? -value : value;
        if (abs > peak) peak = abs;
    }

    private static void WriteOutputSample(byte[] buffer, ref int outPos, float value, WavEncoding outputEncoding)
    {
        switch (outputEncoding)
        {
            case WavEncoding.Pcm16:
            {
                float clamped = Math.Clamp(value, -1f, 1f);
                short sample = (short)Math.Round(clamped * 32767f);
                BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(outPos, 2), sample);
                outPos += 2;
                break;
            }
            case WavEncoding.Pcm24:
            {
                float clamped = Math.Clamp(value, -1f, 1f);
                int sample = (int)Math.Round(clamped * 8388607f);
                buffer[outPos] = (byte)(sample & 0xFF);
                buffer[outPos + 1] = (byte)((sample >> 8) & 0xFF);
                buffer[outPos + 2] = (byte)((sample >> 16) & 0xFF);
                outPos += 3;
                break;
            }
            default:
            {
                BinaryPrimitives.WriteInt32LittleEndian(
                    buffer.AsSpan(outPos, 4),
                    BitConverter.SingleToInt32Bits(value));
                outPos += 4;
                break;
            }
        }
    }

    private static float DecodeSample(byte[] source, int pos, int bitsPerSample, bool isFloat)
    {
        if (isFloat)
        {
            if (bitsPerSample == 32)
                return BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(pos, 4)));
            if (bitsPerSample == 64)
                return (float)BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(source.AsSpan(pos, 8)));
            return 0f;
        }

        return bitsPerSample switch
        {
            8 => (source[pos] - 128) / 128f,
            16 => BinaryPrimitives.ReadInt16LittleEndian(source.AsSpan(pos, 2)) / 32768f,
            24 => DecodePcm24(source, pos),
            32 => BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(pos, 4)) / 2147483648f,
            _ => 0f,
        };
    }

    private static float DecodePcm24(byte[] source, int pos)
    {
        int sample = source[pos] | (source[pos + 1] << 8) | ((sbyte)source[pos + 2] << 16);
        return sample / 8388608f;
    }

    private static string MakeSafePrefix(string? prefix)
    {
        string value = string.IsNullOrWhiteSpace(prefix) ? "recording" : prefix.Trim();
        foreach (char invalid in Path.GetInvalidFileNameChars()) value = value.Replace(invalid, '_');
        value = value.TrimEnd('.', ' ');
        if (value.Length == 0) value = "recording";
        if (value.Length > 64) value = value[..64].TrimEnd('.', ' ');
        return value.Length == 0 ? "recording" : value;
    }

    private static string BuildUniqueFilePath(string directory, string prefix, DateTime when, string extension)
    {
        string baseName = $"{prefix}_{when:yyyy-MM-dd_HH-mm-ss}";
        string candidate = Path.Combine(directory, baseName + extension);
        int suffix = 2;
        while (IsPathTaken(candidate))
        {
            candidate = Path.Combine(directory, $"{baseName}_{suffix++}{extension}");
        }
        return candidate;
    }

    private static bool IsPathTaken(string finalPath) =>
        File.Exists(finalPath)
        || Directory.Exists(finalPath)
        || File.Exists(finalPath + ".partial")
        || File.Exists(finalPath + ".partial.wav")
        || File.Exists(finalPath + ".encoding.mp3");

    private static string MoveToUniquePath(string partialPath, string plannedPath)
    {
        if (!File.Exists(plannedPath))
        {
            try
            {
                File.Move(partialPath, plannedPath);
                return plannedPath;
            }
            catch (IOException) when (File.Exists(plannedPath))
            {
                // Someone took the name between recording start and stop; fall through.
            }
        }

        string? directory = Path.GetDirectoryName(plannedPath);
        string stem = Path.GetFileNameWithoutExtension(plannedPath);
        string extension = Path.GetExtension(plannedPath);
        for (int suffix = 2; suffix < 10000; suffix++)
        {
            string alternative = Path.Combine(directory!, $"{stem}_{suffix}{extension}");
            if (IsPathTaken(alternative)) continue;
            try
            {
                File.Move(partialPath, alternative);
                return alternative;
            }
            catch (IOException) when (File.Exists(alternative))
            {
                // Try the next suffix.
            }
        }
        throw new IOException("No free output file name was available.");
    }

    private static void TryDelete(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* best effort */ }
    }

    private static string FriendlyIoMessage(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "Access to the output folder was denied. Choose a folder you can write to in Settings.",
        DirectoryNotFoundException => "The output folder no longer exists. Choose another folder in Settings.",
        PathTooLongException => "The output folder path is too long. Choose a shorter path in Settings.",
        IOException io when io.Message.Contains("being used by another process", StringComparison.OrdinalIgnoreCase)
            => "The output file is in use by another program. Close it or wait a moment and try again.",
        _ => ex.Message,
    };

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        StopInternal(autoStopForSilence: false);
        if (!WaitForIdle(TimeSpan.FromSeconds(5)))
            ErrorLog.Write(new TimeoutException("The recorder did not become idle while the app was shutting down."));
        _silenceTimer.Dispose();
    }
}
