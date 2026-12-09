namespace CheetingBar.Core.Native;

public sealed record VadOptions(
    int FrameSizeSamples = 512,
    int PreRollFrames = 8,
    float SpeechStartThreshold = 0.50f,
    float SpeechContinueThreshold = 0.35f,
    int SilenceHangoverFrames = 20,
    int MinSpeechFrames = 9,
    int MaxSegmentFrames = 437,
    int ForceFlushMinFrames = 5,
    int MaxTrailingSilenceFrames = 6,
    int IdleTimeoutMs = 700);

/// <summary>
/// Deterministic per-channel VAD speech segmenter that buffers 16 kHz mono float32 audio
/// into 512-sample (32 ms) frames, scores speech probabilities via an injectable scorer,
/// maintains pre-roll, silence hangover, noise rejection, max-segment splitting,
/// WASAPI loopback idle-timeout completion, and manual force-flush.
/// </summary>
public sealed class VadSpeechAccumulator
{
    private readonly Func<float[], float[]> _vadScorer;
    private readonly VadOptions _options;
    private readonly object _lock = new();

    private readonly List<float> _pendingSamples = new();
    private readonly Queue<float[]> _preRoll = new();
    private readonly List<float[]> _speechFrames = new();

    private bool _inSpeech;
    private int _activeSpeechFrames;
    private int _consecutiveSilenceFrames;
    private DateTimeOffset _lastAudioUtc;

    public VadSpeechAccumulator(Func<float[], float[]> vadScorer, VadOptions? options = null)
    {
        _vadScorer = vadScorer ?? throw new ArgumentNullException(nameof(vadScorer));
        _options = options ?? new VadOptions();

        if (_options.FrameSizeSamples <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "FrameSizeSamples must be positive.");
        }
    }

    public VadOptions Options => _options;

    public bool IsInSpeech
    {
        get
        {
            lock (_lock)
            {
                return _inSpeech;
            }
        }
    }

    public int ActiveSpeechFrames
    {
        get
        {
            lock (_lock)
            {
                return _activeSpeechFrames;
            }
        }
    }

    /// <summary>
    /// Feeds 16 kHz mono float32 samples into the accumulator and returns any completed
    /// speech segments ready for ASR transcription.
    /// </summary>
    public IReadOnlyList<float[]> Feed(ReadOnlySpan<float> samples, DateTimeOffset nowUtc)
    {
        if (samples.IsEmpty)
        {
            return Array.Empty<float[]>();
        }

        lock (_lock)
        {
            _lastAudioUtc = nowUtc;

            for (int i = 0; i < samples.Length; i++)
            {
                float v = samples[i];
                _pendingSamples.Add(float.IsFinite(v) ? Math.Clamp(v, -1.0f, 1.0f) : 0.0f);
            }

            int frameSize = _options.FrameSizeSamples;
            int fullFrameCount = _pendingSamples.Count / frameSize;
            if (fullFrameCount == 0)
            {
                return Array.Empty<float[]>();
            }

            int samplesToProcess = fullFrameCount * frameSize;
            var chunk = new float[samplesToProcess];
            _pendingSamples.CopyTo(0, chunk, 0, samplesToProcess);
            _pendingSamples.RemoveRange(0, samplesToProcess);

            float[] probs = _vadScorer(chunk) ?? Array.Empty<float>();
            List<float[]>? emitted = null;

            for (int f = 0; f < fullFrameCount; f++)
            {
                var frame = new float[frameSize];
                Array.Copy(chunk, f * frameSize, frame, 0, frameSize);

                float prob = ResolveFrameProbability(probs, f, fullFrameCount);

                if (!_inSpeech)
                {
                    if (prob >= _options.SpeechStartThreshold)
                    {
                        _inSpeech = true;
                        _activeSpeechFrames = 1;
                        _consecutiveSilenceFrames = 0;

                        while (_preRoll.Count > 0)
                        {
                            _speechFrames.Add(_preRoll.Dequeue());
                        }

                        _speechFrames.Add(frame);
                    }
                    else
                    {
                        EnqueuePreRoll(frame);
                    }
                }
                else
                {
                    _speechFrames.Add(frame);

                    if (prob >= _options.SpeechContinueThreshold)
                    {
                        _activeSpeechFrames++;
                        _consecutiveSilenceFrames = 0;
                    }
                    else
                    {
                        _consecutiveSilenceFrames++;
                    }

                    bool maxReached = _speechFrames.Count >= _options.MaxSegmentFrames;
                    bool hangoverReached = _consecutiveSilenceFrames >= _options.SilenceHangoverFrames;

                    if (hangoverReached || maxReached)
                    {
                        int trimTrailing = hangoverReached
                            ? Math.Max(0, _consecutiveSilenceFrames - _options.MaxTrailingSilenceFrames)
                            : 0;

                        float[]? segment = FinalizeCurrentSegment(
                            minRequiredSpeechFrames: _options.MinSpeechFrames,
                            trimTrailingFrames: trimTrailing,
                            includePartialTail: false);

                        if (segment is not null)
                        {
                            emitted ??= new List<float[]>(1);
                            emitted.Add(segment);
                        }
                    }
                }
            }

            return emitted is null ? Array.Empty<float[]>() : emitted;
        }
    }

    /// <summary>
    /// Finalizes a pending speech segment if no audio callbacks have arrived for longer
    /// than IdleTimeoutMs (essential for WASAPI loopback, which pauses callbacks on silence).
    /// </summary>
    public float[]? CheckIdleTimeout(DateTimeOffset nowUtc)
    {
        lock (_lock)
        {
            if (!_inSpeech)
            {
                return null;
            }

            if ((nowUtc - _lastAudioUtc).TotalMilliseconds <= _options.IdleTimeoutMs)
            {
                return null;
            }

            return FinalizeCurrentSegment(
                minRequiredSpeechFrames: _options.MinSpeechFrames,
                trimTrailingFrames: 0,
                includePartialTail: true);
        }
    }

    /// <summary>
    /// Immediately flushes any in-progress speech longer than ForceFlushMinFrames (~160 ms),
    /// even if silence hangover has not occurred yet (triggered on Alt+Q).
    /// </summary>
    public float[]? ForceFlush()
    {
        lock (_lock)
        {
            if (!_inSpeech)
            {
                _pendingSamples.Clear();
                _preRoll.Clear();
                return null;
            }

            return FinalizeCurrentSegment(
                minRequiredSpeechFrames: _options.ForceFlushMinFrames,
                trimTrailingFrames: 0,
                includePartialTail: true);
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _pendingSamples.Clear();
            _preRoll.Clear();
            _speechFrames.Clear();
            _inSpeech = false;
            _activeSpeechFrames = 0;
            _consecutiveSilenceFrames = 0;
        }
    }

    private void EnqueuePreRoll(float[] frame)
    {
        if (_options.PreRollFrames <= 0)
        {
            return;
        }

        _preRoll.Enqueue(frame);
        while (_preRoll.Count > _options.PreRollFrames)
        {
            _preRoll.Dequeue();
        }
    }

    private float[]? FinalizeCurrentSegment(int minRequiredSpeechFrames, int trimTrailingFrames, bool includePartialTail)
    {
        float[]? result = null;

        if (_activeSpeechFrames >= minRequiredSpeechFrames && _speechFrames.Count > 0)
        {
            int frameCountToKeep = Math.Max(1, _speechFrames.Count - trimTrailingFrames);
            int frameSamples = frameCountToKeep * _options.FrameSizeSamples;
            int tailSamples = includePartialTail ? _pendingSamples.Count : 0;

            result = new float[frameSamples + tailSamples];
            int offset = 0;
            for (int i = 0; i < frameCountToKeep; i++)
            {
                float[] frame = _speechFrames[i];
                Array.Copy(frame, 0, result, offset, frame.Length);
                offset += frame.Length;
            }

            if (tailSamples > 0)
            {
                _pendingSamples.CopyTo(0, result, offset, tailSamples);
            }
        }

        if (includePartialTail)
        {
            _pendingSamples.Clear();
        }

        _speechFrames.Clear();
        _preRoll.Clear();
        _inSpeech = false;
        _activeSpeechFrames = 0;
        _consecutiveSilenceFrames = 0;

        return result;
    }

    private static float ResolveFrameProbability(float[] probs, int frameIndex, int totalFrames)
    {
        if (probs.Length == 0)
        {
            return 0.0f;
        }

        if (probs.Length == totalFrames)
        {
            float p = probs[frameIndex];
            return float.IsFinite(p) ? p : 0.0f;
        }

        // If native VAD returned fewer/more frames than fed, align to the tail (most recent frames)
        if (probs.Length > totalFrames)
        {
            int start = probs.Length - totalFrames;
            float p = probs[start + frameIndex];
            return float.IsFinite(p) ? p : 0.0f;
        }

        int mappedIndex = Math.Min(frameIndex * probs.Length / totalFrames, probs.Length - 1);
        float mapped = probs[mappedIndex];
        return float.IsFinite(mapped) ? mapped : 0.0f;
    }
}
