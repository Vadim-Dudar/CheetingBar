using System.Buffers.Binary;
using System.Runtime.InteropServices;
using NAudio.Wave;

namespace CheetingBar.Core.Audio;

/// <summary>
/// Converts arbitrary NAudio PCM16 / IEEE Float32 (1..8 channels, any sample rate)
/// buffers into finite, clamped [-1.0, 1.0] 16 kHz mono float32 samples suitable for
/// Handy Silero VAD and Parakeet ASR.
/// </summary>
public sealed class AudioResampler
{
    public const int TargetSampleRate = 16_000;

    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");

    private float[] _carryover = Array.Empty<float>();
    private double _fractionalOffset;
    private int _lastSourceSampleRate;
    private byte[] _byteCarryover = Array.Empty<byte>();
    private int _lastBytesPerFrame;

    /// <summary>
    /// Stateful streaming conversion that preserves fractional sample phase across
    /// consecutive audio callbacks (avoiding sample drift/clicks at rates like 44.1 kHz).
    /// </summary>
    public float[] Process(byte[] buffer, int bytesRecorded, WaveFormat format)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentNullException.ThrowIfNull(format);

        if (bytesRecorded <= 0)
        {
            return Array.Empty<float>();
        }

        int clampedBytes = Math.Min(bytesRecorded, buffer.Length);
        return Process(buffer.AsSpan(0, clampedBytes), format);
    }

    /// <summary>
    /// Stateful streaming conversion over a byte span.
    /// </summary>
    public float[] Process(ReadOnlySpan<byte> buffer, WaveFormat format)
    {
        ArgumentNullException.ThrowIfNull(format);

        if (buffer.IsEmpty)
        {
            return Array.Empty<float>();
        }

        int bytesPerFrame = GetBytesPerFrame(format);
        if (_lastBytesPerFrame != bytesPerFrame)
        {
            _byteCarryover = Array.Empty<byte>();
            _lastBytesPerFrame = bytesPerFrame;
        }

        float[] mono;
        if (_byteCarryover.Length > 0)
        {
            int totalBytes = _byteCarryover.Length + buffer.Length;
            int usableBytes = (totalBytes / bytesPerFrame) * bytesPerFrame;
            int remainder = totalBytes - usableBytes;

            if (usableBytes == 0)
            {
                var grown = new byte[totalBytes];
                Array.Copy(_byteCarryover, 0, grown, 0, _byteCarryover.Length);
                buffer.CopyTo(grown.AsSpan(_byteCarryover.Length));
                _byteCarryover = grown;
                return Array.Empty<float>();
            }

            var aligned = new byte[usableBytes];
            int prevLen = _byteCarryover.Length;
            Array.Copy(_byteCarryover, 0, aligned, 0, prevLen);
            int fromBufferForUsable = usableBytes - prevLen;
            buffer.Slice(0, fromBufferForUsable).CopyTo(aligned.AsSpan(prevLen));

            if (remainder > 0)
            {
                _byteCarryover = buffer.Slice(fromBufferForUsable, remainder).ToArray();
            }
            else
            {
                _byteCarryover = Array.Empty<byte>();
            }

            mono = DecodeToMonoFloat(aligned, format);
        }
        else
        {
            int usableBytes = (buffer.Length / bytesPerFrame) * bytesPerFrame;
            int remainder = buffer.Length - usableBytes;
            if (remainder > 0)
            {
                _byteCarryover = buffer.Slice(usableBytes, remainder).ToArray();
            }

            if (usableBytes == 0)
            {
                return Array.Empty<float>();
            }

            mono = DecodeToMonoFloat(buffer.Slice(0, usableBytes), format);
        }

        if (mono.Length == 0)
        {
            return Array.Empty<float>();
        }

        int sourceRate = format.SampleRate;
        if (sourceRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(format), "Sample rate must be positive.");
        }

        if (sourceRate == TargetSampleRate)
        {
            _carryover = Array.Empty<float>();
            _fractionalOffset = 0.0;
            _lastSourceSampleRate = 0;
            return mono;
        }

        if (_lastSourceSampleRate != sourceRate)
        {
            _carryover = Array.Empty<float>();
            _fractionalOffset = 0.0;
            _lastSourceSampleRate = sourceRate;
        }

        float[] combined;
        if (_carryover.Length > 0)
        {
            combined = new float[_carryover.Length + mono.Length];
            Array.Copy(_carryover, 0, combined, 0, _carryover.Length);
            Array.Copy(mono, 0, combined, _carryover.Length, mono.Length);
        }
        else
        {
            combined = mono;
        }

        double ratio = (double)sourceRate / TargetSampleRate;

        if (sourceRate > TargetSampleRate)
        {
            // Area-averaging (box filter) downsampling with exact fractional boundary tracking
            double available = combined.Length - _fractionalOffset;
            if (available < ratio)
            {
                _carryover = combined;
                return Array.Empty<float>();
            }

            int outCount = (int)Math.Floor(available / ratio);
            var output = new float[outCount];

            double pos = _fractionalOffset;
            for (int i = 0; i < outCount; i++)
            {
                double endPos = pos + ratio;
                output[i] = IntegrateRange(combined, pos, endPos, ratio);
                pos = endPos;
            }

            int consumedWhole = (int)Math.Floor(pos);
            _fractionalOffset = pos - consumedWhole;

            int remaining = combined.Length - consumedWhole;
            if (remaining > 0)
            {
                _carryover = new float[remaining];
                Array.Copy(combined, consumedWhole, _carryover, 0, remaining);
            }
            else
            {
                _carryover = Array.Empty<float>();
            }

            return output;
        }
        else
        {
            // Upsampling via linear interpolation with fractional carryover
            if (combined.Length < 2)
            {
                _carryover = combined;
                return Array.Empty<float>();
            }

            double maxPos = combined.Length - 1;
            int outCount = 0;
            double scan = _fractionalOffset;
            while (scan < maxPos)
            {
                outCount++;
                scan += ratio;
            }

            if (outCount == 0)
            {
                _carryover = combined;
                return Array.Empty<float>();
            }

            var output = new float[outCount];
            double pos = _fractionalOffset;
            for (int i = 0; i < outCount; i++)
            {
                int idx = (int)Math.Floor(pos);
                double frac = pos - idx;
                float s0 = combined[idx];
                float s1 = combined[idx + 1];
                output[i] = SanitizeSample((float)(s0 + (s1 - s0) * frac));
                pos += ratio;
            }

            int consumedWhole = (int)Math.Floor(pos);
            _fractionalOffset = pos - consumedWhole;

            int remaining = combined.Length - consumedWhole;
            if (remaining > 0)
            {
                _carryover = new float[remaining];
                Array.Copy(combined, consumedWhole, _carryover, 0, remaining);
            }
            else
            {
                _carryover = Array.Empty<float>();
            }

            return output;
        }
    }

    public void Reset()
    {
        _carryover = Array.Empty<float>();
        _fractionalOffset = 0.0;
        _lastSourceSampleRate = 0;
        _byteCarryover = Array.Empty<byte>();
        _lastBytesPerFrame = 0;
    }

    /// <summary>
    /// Pure stateless conversion from NAudio byte buffer to 16 kHz mono float32.
    /// </summary>
    public static float[] To16kMono(byte[] buffer, int bytesRecorded, WaveFormat format)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentNullException.ThrowIfNull(format);

        if (bytesRecorded <= 0)
        {
            return Array.Empty<float>();
        }

        int clampedBytes = Math.Min(bytesRecorded, buffer.Length);
        return To16kMono(buffer.AsSpan(0, clampedBytes), format);
    }

    /// <summary>
    /// Pure stateless conversion from a raw audio byte span to 16 kHz mono float32.
    /// </summary>
    public static float[] To16kMono(ReadOnlySpan<byte> buffer, WaveFormat format)
    {
        ArgumentNullException.ThrowIfNull(format);

        if (buffer.IsEmpty)
        {
            return Array.Empty<float>();
        }

        float[] mono = DecodeToMonoFloat(buffer, format);
        return ResampleMonoTo16k(mono, format.SampleRate);
    }

    /// <summary>
    /// Pure stateless conversion from interleaved IEEE float32 samples to 16 kHz mono float32.
    /// </summary>
    public static float[] ResampleFloatTo16kMono(ReadOnlySpan<float> interleaved, int sampleRate, int channels)
    {
        float[] mono = DownmixFloatToMono(interleaved, channels);
        return ResampleMonoTo16k(mono, sampleRate);
    }

    /// <summary>
    /// Pure stateless conversion from interleaved 16-bit PCM samples to 16 kHz mono float32.
    /// </summary>
    public static float[] ResamplePcm16To16kMono(ReadOnlySpan<short> interleaved, int sampleRate, int channels)
    {
        float[] mono = DownmixPcm16ToMono(interleaved, channels);
        return ResampleMonoTo16k(mono, sampleRate);
    }

    /// <summary>
    /// Downmixes interleaved float32 samples (1..8 channels) to sanitized mono float32.
    /// </summary>
    public static float[] DownmixFloatToMono(ReadOnlySpan<float> interleaved, int channels)
    {
        ValidateChannels(channels);

        int frames = interleaved.Length / channels;
        if (frames == 0)
        {
            return Array.Empty<float>();
        }

        var mono = new float[frames];
        if (channels == 1)
        {
            for (int i = 0; i < frames; i++)
            {
                mono[i] = SanitizeSample(interleaved[i]);
            }
        }
        else
        {
            float invChannels = 1.0f / channels;
            for (int f = 0; f < frames; f++)
            {
                int baseIdx = f * channels;
                float sum = 0.0f;
                for (int c = 0; c < channels; c++)
                {
                    sum += SanitizeSample(interleaved[baseIdx + c]);
                }

                mono[f] = SanitizeSample(sum * invChannels);
            }
        }

        return mono;
    }

    /// <summary>
    /// Downmixes interleaved signed 16-bit PCM samples (1..8 channels) to sanitized mono float32.
    /// </summary>
    public static float[] DownmixPcm16ToMono(ReadOnlySpan<short> interleaved, int channels)
    {
        ValidateChannels(channels);

        int frames = interleaved.Length / channels;
        if (frames == 0)
        {
            return Array.Empty<float>();
        }

        var mono = new float[frames];
        const float pcm16Scale = 1.0f / 32768.0f;

        if (channels == 1)
        {
            for (int i = 0; i < frames; i++)
            {
                mono[i] = SanitizeSample(interleaved[i] * pcm16Scale);
            }
        }
        else
        {
            float scale = pcm16Scale / channels;
            for (int f = 0; f < frames; f++)
            {
                int baseIdx = f * channels;
                int sum = 0;
                for (int c = 0; c < channels; c++)
                {
                    sum += interleaved[baseIdx + c];
                }

                mono[f] = SanitizeSample(sum * scale);
            }
        }

        return mono;
    }

    /// <summary>
    /// Resamples mono float32 audio from <paramref name="sourceSampleRate"/> to 16 kHz.
    /// </summary>
    public static float[] ResampleMonoTo16k(ReadOnlySpan<float> monoSamples, int sourceSampleRate)
    {
        if (sourceSampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceSampleRate), "Sample rate must be positive.");
        }

        if (monoSamples.IsEmpty)
        {
            return Array.Empty<float>();
        }

        if (sourceSampleRate == TargetSampleRate)
        {
            var copy = new float[monoSamples.Length];
            for (int i = 0; i < monoSamples.Length; i++)
            {
                copy[i] = SanitizeSample(monoSamples[i]);
            }

            return copy;
        }

        double ratio = (double)sourceSampleRate / TargetSampleRate;

        if (sourceSampleRate > TargetSampleRate)
        {
            int outLength = (int)Math.Floor(monoSamples.Length / ratio);
            if (outLength == 0)
            {
                return Array.Empty<float>();
            }

            var output = new float[outLength];
            for (int i = 0; i < outLength; i++)
            {
                double start = i * ratio;
                double end = start + ratio;
                output[i] = IntegrateRange(monoSamples, start, end, ratio);
            }

            return output;
        }
        else
        {
            int outLength = (int)Math.Round(monoSamples.Length / ratio);
            if (outLength == 0)
            {
                return Array.Empty<float>();
            }

            var output = new float[outLength];
            int lastIdx = monoSamples.Length - 1;
            for (int i = 0; i < outLength; i++)
            {
                double srcPos = i * ratio;
                int idx0 = Math.Min((int)Math.Floor(srcPos), lastIdx);
                int idx1 = Math.Min(idx0 + 1, lastIdx);
                double frac = srcPos - idx0;
                float s0 = SanitizeSample(monoSamples[idx0]);
                float s1 = SanitizeSample(monoSamples[idx1]);
                output[i] = SanitizeSample((float)(s0 + (s1 - s0) * frac));
            }

            return output;
        }
    }

    /// <summary>
    /// Replaces NaN/Infinity with 0.0f and clamps finite values to [-1.0f, 1.0f].
    /// </summary>
    public static float SanitizeSample(float value)
    {
        if (!float.IsFinite(value))
        {
            return 0.0f;
        }

        return Math.Clamp(value, -1.0f, 1.0f);
    }

    private static int GetBytesPerFrame(WaveFormat format)
    {
        int channels = format.Channels;
        ValidateChannels(channels);

        bool isFloat = IsIeeeFloatFormat(format);
        bool isPcm = IsPcmFormat(format);

        if (isFloat && format.BitsPerSample == 32)
        {
            return channels * sizeof(float);
        }

        if (isPcm && format.BitsPerSample == 16)
        {
            return channels * sizeof(short);
        }

        if (isPcm && format.BitsPerSample == 24)
        {
            return channels * 3;
        }

        if (isPcm && format.BitsPerSample == 32)
        {
            return channels * sizeof(int);
        }

        throw new NotSupportedException(
            $"Unsupported audio format: Encoding={format.Encoding}, BitsPerSample={format.BitsPerSample}, Channels={format.Channels}, SampleRate={format.SampleRate}.");
    }

    private static float[] DecodeToMonoFloat(ReadOnlySpan<byte> buffer, WaveFormat format)
    {
        int channels = format.Channels;
        ValidateChannels(channels);

        bool isFloat = IsIeeeFloatFormat(format);
        bool isPcm = IsPcmFormat(format);

        if (isFloat && format.BitsPerSample == 32)
        {
            int bytesPerFrame = channels * sizeof(float);
            int usableBytes = (buffer.Length / bytesPerFrame) * bytesPerFrame;
            if (usableBytes == 0)
            {
                return Array.Empty<float>();
            }

            ReadOnlySpan<float> floatSpan = MemoryMarshal.Cast<byte, float>(buffer.Slice(0, usableBytes));
            return DownmixFloatToMono(floatSpan, channels);
        }

        if (isPcm && format.BitsPerSample == 16)
        {
            int bytesPerFrame = channels * sizeof(short);
            int usableBytes = (buffer.Length / bytesPerFrame) * bytesPerFrame;
            if (usableBytes == 0)
            {
                return Array.Empty<float>();
            }

            ReadOnlySpan<short> shortSpan = MemoryMarshal.Cast<byte, short>(buffer.Slice(0, usableBytes));
            return DownmixPcm16ToMono(shortSpan, channels);
        }

        if (isPcm && format.BitsPerSample == 24)
        {
            int bytesPerFrame = channels * 3;
            int frames = buffer.Length / bytesPerFrame;
            if (frames == 0)
            {
                return Array.Empty<float>();
            }

            var mono = new float[frames];
            const float scale = 1.0f / 8388608.0f;
            float invChannels = 1.0f / channels;

            for (int f = 0; f < frames; f++)
            {
                int frameOffset = f * bytesPerFrame;
                float sum = 0.0f;
                for (int c = 0; c < channels; c++)
                {
                    int o = frameOffset + c * 3;
                    int sample24 = buffer[o] | (buffer[o + 1] << 8) | ((sbyte)buffer[o + 2] << 16);
                    sum += sample24 * scale;
                }

                mono[f] = SanitizeSample(sum * invChannels);
            }

            return mono;
        }

        if (isPcm && format.BitsPerSample == 32)
        {
            int bytesPerFrame = channels * sizeof(int);
            int frames = buffer.Length / bytesPerFrame;
            if (frames == 0)
            {
                return Array.Empty<float>();
            }

            var mono = new float[frames];
            const double scale = 1.0 / 2147483648.0;
            double invChannels = 1.0 / channels;

            for (int f = 0; f < frames; f++)
            {
                int frameOffset = f * bytesPerFrame;
                double sum = 0.0;
                for (int c = 0; c < channels; c++)
                {
                    int sample32 = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(frameOffset + c * 4, 4));
                    sum += sample32 * scale;
                }

                mono[f] = SanitizeSample((float)(sum * invChannels));
            }

            return mono;
        }

        throw new NotSupportedException(
            $"Unsupported audio format: Encoding={format.Encoding}, BitsPerSample={format.BitsPerSample}, Channels={format.Channels}, SampleRate={format.SampleRate}.");
    }

    private static bool IsIeeeFloatFormat(WaveFormat format)
    {
        if (format.Encoding == WaveFormatEncoding.IeeeFloat)
        {
            return true;
        }

        if (format.Encoding == WaveFormatEncoding.Extensible && format is WaveFormatExtensible ext)
        {
            return ext.SubFormat == SubtypeIeeeFloat;
        }

        return false;
    }

    private static bool IsPcmFormat(WaveFormat format)
    {
        if (format.Encoding == WaveFormatEncoding.Pcm)
        {
            return true;
        }

        if (format.Encoding == WaveFormatEncoding.Extensible && format is WaveFormatExtensible ext)
        {
            return ext.SubFormat == SubtypePcm;
        }

        return false;
    }

    private static float IntegrateRange(ReadOnlySpan<float> samples, double start, double end, double width)
    {
        int startIdx = (int)Math.Floor(start);
        int endIdx = (int)Math.Floor(end);
        int maxIdx = samples.Length - 1;

        if (startIdx >= samples.Length)
        {
            return 0.0f;
        }

        double acc = 0.0;
        for (int idx = startIdx; idx <= endIdx && idx <= maxIdx; idx++)
        {
            double segStart = Math.Max(start, idx);
            double segEnd = Math.Min(end, idx + 1.0);
            double weight = segEnd - segStart;
            if (weight > 0.0)
            {
                acc += SanitizeSample(samples[idx]) * weight;
            }
        }

        return SanitizeSample((float)(acc / width));
    }

    private static void ValidateChannels(int channels)
    {
        if (channels < 1 || channels > 8)
        {
            throw new ArgumentOutOfRangeException(nameof(channels), $"Channel count {channels} must be in range 1..8.");
        }
    }
}
