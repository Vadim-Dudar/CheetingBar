using System.Runtime.InteropServices;
using CheetingBar.Core.Audio;
using NAudio.Wave;

namespace CheetingBar.App.Services;

/// <summary>
/// Captures microphone audio strictly in RAM (16 kHz, 16-bit mono PCM) for the
/// interactive Voice Exam Prep interview and encodes it to WAV bytes on stop.
/// Never writes audio data to disk.
/// </summary>
public sealed class VoicePrepRecorder : IDisposable
{
    public const int SampleRate = Pcm16WavEncoder.DefaultSampleRate; // 16_000 Hz
    private const int MaxRecordingSeconds = 90;
    private const int MaxSamples = SampleRate * MaxRecordingSeconds;

    private readonly object _sync = new();
    private readonly List<float> _samples = new(SampleRate * 10);
    private WaveInEvent? _waveIn;
    private bool _disposed;

    public event Action<double>? AudioLevelChanged;

    public bool IsRecording
    {
        get
        {
            lock (_sync)
            {
                return _waveIn is not null;
            }
        }
    }

    public void StartRecording(string? preferredDeviceName = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        CancelRecording();

        if (WaveInEvent.DeviceCount <= 0)
        {
            throw new InvalidOperationException("Не знайдено жодного мікрофона для запису.");
        }

        int deviceIndex = ResolveDeviceIndex(preferredDeviceName);

        var waveIn = new WaveInEvent
        {
            DeviceNumber = deviceIndex,
            WaveFormat = new WaveFormat(SampleRate, 16, 1),
            BufferMilliseconds = 50
        };

        waveIn.DataAvailable += OnDataAvailable;
        waveIn.RecordingStopped += OnRecordingStopped;

        lock (_sync)
        {
            ClearBufferUnsafe();
            _waveIn = waveIn;
        }

        try
        {
            waveIn.StartRecording();
        }
        catch
        {
            CancelRecording();
            throw;
        }
    }

    public byte[] StopRecordingAndEncodeWav()
    {
        WaveInEvent? waveIn;
        float[] snapshot;

        lock (_sync)
        {
            waveIn = _waveIn;
            _waveIn = null;
        }

        if (waveIn is not null)
        {
            waveIn.DataAvailable -= OnDataAvailable;
            waveIn.RecordingStopped -= OnRecordingStopped;

            try
            {
                waveIn.StopRecording();
            }
            catch
            {
                // Ignore transient WinMM stop errors.
            }

            try
            {
                waveIn.Dispose();
            }
            catch
            {
                // Ignore dispose errors.
            }
        }

        lock (_sync)
        {
            if (_samples.Count == 0)
            {
                snapshot = Array.Empty<float>();
            }
            else
            {
                snapshot = _samples.ToArray();
            }

            ClearBufferUnsafe();
        }

        AudioLevelChanged?.Invoke(0.0);

        if (snapshot.Length == 0)
        {
            return Array.Empty<byte>();
        }

        try
        {
            return Pcm16WavEncoder.Encode(snapshot, SampleRate);
        }
        finally
        {
            Array.Clear(snapshot, 0, snapshot.Length);
        }
    }

    public void CancelRecording()
    {
        WaveInEvent? waveIn;
        lock (_sync)
        {
            waveIn = _waveIn;
            _waveIn = null;
        }

        if (waveIn is not null)
        {
            waveIn.DataAvailable -= OnDataAvailable;
            waveIn.RecordingStopped -= OnRecordingStopped;

            try
            {
                waveIn.StopRecording();
            }
            catch
            {
                // Ignore stop errors.
            }

            try
            {
                waveIn.Dispose();
            }
            catch
            {
                // Ignore dispose errors.
            }
        }

        lock (_sync)
        {
            ClearBufferUnsafe();
        }

        AudioLevelChanged?.Invoke(0.0);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelRecording();
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0)
        {
            return;
        }

        int sampleCount = e.BytesRecorded / 2;
        if (sampleCount <= 0)
        {
            return;
        }

        double sumSquares = 0.0;

        lock (_sync)
        {
            if (_waveIn is null)
            {
                return;
            }

            for (int i = 0; i < sampleCount; i++)
            {
                short pcm16 = BitConverter.ToInt16(e.Buffer, i * 2);
                float normalized = pcm16 / 32768f;
                sumSquares += normalized * normalized;

                if (_samples.Count < MaxSamples)
                {
                    _samples.Add(normalized);
                }
            }
        }

        double rms = Math.Sqrt(sumSquares / sampleCount);
        // Amplify slightly for natural visual responsiveness in UI meters (clamped 0..1).
        double visualLevel = Math.Clamp(rms * 4.5, 0.0, 1.0);
        AudioLevelChanged?.Invoke(visualLevel);
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        AudioLevelChanged?.Invoke(0.0);
    }

    private void ClearBufferUnsafe()
    {
        if (_samples.Count > 0)
        {
            var span = CollectionsMarshal.AsSpan(_samples);
            span.Clear();
            _samples.Clear();
        }

        _samples.TrimExcess();
    }

    private static int ResolveDeviceIndex(string? preferredDeviceName)
    {
        if (string.IsNullOrWhiteSpace(preferredDeviceName))
        {
            return 0;
        }

        string trimmed = preferredDeviceName.Trim();
        int count = WaveInEvent.DeviceCount;

        for (int i = 0; i < count; i++)
        {
            try
            {
                var caps = WaveInEvent.GetCapabilities(i);
                if (string.IsNullOrWhiteSpace(caps.ProductName))
                {
                    continue;
                }

                // WinMM ProductName is truncated to 31 chars, so check prefix/contains both ways.
                if (trimmed.StartsWith(caps.ProductName, StringComparison.OrdinalIgnoreCase) ||
                    caps.ProductName.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Contains(caps.ProductName, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            catch
            {
                // Ignore capability query failures on individual devices.
            }
        }

        return 0;
    }
}
