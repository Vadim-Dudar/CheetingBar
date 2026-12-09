namespace CheetingBar.Core.Audio;

/// <summary>
/// Zero-dependency 16 kHz mono Voice Activity Detector based on high-pass filtered
/// frame energy, adaptive noise-floor tracking, and zero-crossing rate gating.
/// Outputs 0.0..1.0 probabilities per 512-sample (32 ms) frame compatible with VadSpeechAccumulator.
/// </summary>
public sealed class EnergySpeechVad
{
    public const int DefaultFrameSize = 512;

    private const float HighPassAlpha = 0.94f; // ~150 Hz cutoff at 16 kHz (suppresses hum & desk thumps)
    private readonly int _frameSize;
    private readonly bool _isLoopback;
    private readonly float _minSpeechRms;
    private readonly float _snrMultiplier;
    private readonly object _lock = new();

    private float _prevInput;
    private float _prevHighPass;
    private float _noiseFloorRms;
    private float _smoothedProb;

    public EnergySpeechVad(bool isLoopback, int frameSize = DefaultFrameSize)
    {
        if (frameSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frameSize));
        }

        _frameSize = frameSize;
        _isLoopback = isLoopback;

        // Digital WASAPI loopback has virtually zero noise floor; microphone needs adaptive room-noise tracking.
        _minSpeechRms = isLoopback ? 0.0055f : 0.011f;
        _snrMultiplier = isLoopback ? 2.2f : 2.6f;
        _noiseFloorRms = isLoopback ? 0.0012f : 0.005f;
    }

    public float[] ScoreFrames(float[] pcm16k)
    {
        if (pcm16k is null || pcm16k.Length == 0)
        {
            return Array.Empty<float>();
        }

        int frameCount = pcm16k.Length / _frameSize;
        if (frameCount <= 0)
        {
            return Array.Empty<float>();
        }

        var scores = new float[frameCount];

        lock (_lock)
        {
            for (int f = 0; f < frameCount; f++)
            {
                int offset = f * _frameSize;
                scores[f] = ScoreSingleFrameUnsafe(pcm16k.AsSpan(offset, _frameSize));
            }
        }

        return scores;
    }

    public void Reset()
    {
        lock (_lock)
        {
            _prevInput = 0f;
            _prevHighPass = 0f;
            _smoothedProb = 0f;
            _noiseFloorRms = _isLoopback ? 0.0012f : 0.005f;
        }
    }

    private float ScoreSingleFrameUnsafe(ReadOnlySpan<float> frame)
    {
        double sumSq = 0.0;
        int zeroCrossings = 0;
        float prevFiltered = _prevHighPass;

        for (int i = 0; i < frame.Length; i++)
        {
            float sample = frame[i];
            if (!float.IsFinite(sample))
            {
                sample = 0f;
            }

            // 1st-order high-pass filter: y[n] = alpha * (y[n-1] + x[n] - x[n-1])
            float filtered = HighPassAlpha * (_prevHighPass + sample - _prevInput);
            _prevInput = sample;
            _prevHighPass = filtered;

            sumSq += (double)filtered * filtered;

            if (i > 0 && ((filtered >= 0f && prevFiltered < 0f) || (filtered < 0f && prevFiltered >= 0f)))
            {
                zeroCrossings++;
            }

            prevFiltered = filtered;
        }

        float rms = (float)Math.Sqrt(sumSq / frame.Length);
        float zcr = (float)zeroCrossings / frame.Length;

        float dynamicThreshold = Math.Max(_minSpeechRms, _noiseFloorRms * _snrMultiplier);
        float rawProb;

        if (rms <= dynamicThreshold * 0.55f)
        {
            rawProb = 0.0f;
            // Track background noise floor downward quickly, upward gently.
            float rate = rms < _noiseFloorRms ? 0.15f : 0.025f;
            _noiseFloorRms = Math.Clamp(
                _noiseFloorRms + rate * (rms - _noiseFloorRms),
                _isLoopback ? 0.0005f : 0.002f,
                _isLoopback ? 0.015f : 0.045f);
        }
        else
        {
            // Map RMS relative to dynamicThreshold onto [0..1]
            float ratio = rms / Math.Max(dynamicThreshold, 1e-5f);
            rawProb = Math.Clamp((ratio - 0.55f) / 0.85f, 0.0f, 1.0f);

            // Suppress extreme ultra-high ZCR pure hiss on microphones
            if (!_isLoopback && zcr > 0.55f && rms < dynamicThreshold * 2.0f)
            {
                rawProb *= 0.45f;
            }
        }

        // Fast attack, slightly smoother release for stable speech detection
        float smoothAlpha = rawProb >= _smoothedProb ? 0.72f : 0.45f;
        _smoothedProb = _smoothedProb + smoothAlpha * (rawProb - _smoothedProb);
        return Math.Clamp(_smoothedProb, 0.0f, 1.0f);
    }
}
