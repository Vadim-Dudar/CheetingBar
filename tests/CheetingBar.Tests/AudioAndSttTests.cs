using System.Runtime.InteropServices;
using CheetingBar.Core.Audio;
using CheetingBar.Core.Config;
using CheetingBar.Core.Models;
using CheetingBar.Core.Native;
using NAudio.Wave;

namespace CheetingBar.Tests;

public sealed class AudioAndSttTests
{
    // --- AudioResampler Tests ---

    [Fact]
    public void AudioResampler_48kHzStereoFloat_DownmixesAndResamplesTo16kMono()
    {
        const int sourceRate = 48_000;
        const int channels = 2;
        const int frames = sourceRate; // 1 second
        var interleaved = new float[frames * channels];

        // Left = +0.8 * sin(440 Hz), Right = +0.2 * sin(440 Hz) => average mono = 0.5 * sin(440 Hz)
        for (int i = 0; i < frames; i++)
        {
            float sine = MathF.Sin(2.0f * MathF.PI * 440.0f * i / sourceRate);
            interleaved[i * 2] = 0.8f * sine;
            interleaved[i * 2 + 1] = 0.2f * sine;
        }

        byte[] rawBytes = MemoryMarshal.AsBytes(interleaved.AsSpan()).ToArray();
        WaveFormat format = WaveFormat.CreateIeeeFloatWaveFormat(sourceRate, channels);

        float[] output = AudioResampler.To16kMono(rawBytes, rawBytes.Length, format);

        Assert.Equal(16_000, output.Length);
        Assert.All(output, sample =>
        {
            Assert.True(float.IsFinite(sample));
            Assert.InRange(sample, -1.0f, 1.0f);
        });

        float peak = output.Max(MathF.Abs);
        Assert.InRange(peak, 0.45f, 0.52f);
    }

    [Fact]
    public void AudioResampler_44100HzPcm16Stereo_ConvertsTo16kMono()
    {
        const int sourceRate = 44_100;
        const int channels = 2;
        const int frames = sourceRate; // 1 second
        var pcm16 = new short[frames * channels];

        // Constant +16384 on both channels => +0.5f mono
        for (int i = 0; i < frames; i++)
        {
            pcm16[i * 2] = 16384;
            pcm16[i * 2 + 1] = 16384;
        }

        byte[] rawBytes = MemoryMarshal.AsBytes(pcm16.AsSpan()).ToArray();
        var format = new WaveFormat(sourceRate, 16, channels);

        float[] output = AudioResampler.To16kMono(rawBytes, rawBytes.Length, format);

        Assert.Equal(16_000, output.Length);
        Assert.All(output, sample => Assert.InRange(sample, 0.499f, 0.501f));
    }

    [Fact]
    public void AudioResampler_SanitizesNaNInfinityAndOutOfRangeValues()
    {
        var dirty = new[]
        {
            float.NaN,
            float.PositiveInfinity,
            float.NegativeInfinity,
            2.5f,
            -3.7f,
            0.25f
        };

        byte[] rawBytes = MemoryMarshal.AsBytes(dirty.AsSpan()).ToArray();
        WaveFormat format = WaveFormat.CreateIeeeFloatWaveFormat(16_000, 1);

        float[] output = AudioResampler.To16kMono(rawBytes, rawBytes.Length, format);

        Assert.Equal(6, output.Length);
        Assert.Equal(0.0f, output[0]);
        Assert.Equal(0.0f, output[1]);
        Assert.Equal(0.0f, output[2]);
        Assert.Equal(1.0f, output[3]);
        Assert.Equal(-1.0f, output[4]);
        Assert.Equal(0.25f, output[5], precision: 5);
    }

    [Fact]
    public void AudioResampler_StreamingProcess_PreservesExactSampleCountAcross44100Chunks()
    {
        const int sourceRate = 44_100;
        var format = WaveFormat.CreateIeeeFloatWaveFormat(sourceRate, 1);
        var resampler = new AudioResampler();

        var input = new float[sourceRate]; // 1 full second
        Array.Fill(input, 0.3f);
        byte[] allBytes = MemoryMarshal.AsBytes(input.AsSpan()).ToArray();

        int totalOut = 0;
        const int chunkBytes = 448 * sizeof(float); // typical ~10ms WASAPI callback chunk
        for (int offset = 0; offset < allBytes.Length; offset += chunkBytes)
        {
            int len = Math.Min(chunkBytes, allBytes.Length - offset);
            float[] part = resampler.Process(allBytes.AsSpan(offset, len), format);
            totalOut += part.Length;
        }

        // Exact 16,000 samples (within +-1 sample due to fractional tail remaining in carryover)
        Assert.InRange(totalOut, 15_999, 16_000);
    }

    // --- VadSpeechAccumulator Tests ---

    [Fact]
    public void VadSpeechAccumulator_PreservesPreRollAndFinalizesAfterHangover()
    {
        const int frameSize = 512;
        var scriptedProbs = new Queue<float>();
        var accumulator = new VadSpeechAccumulator(chunk =>
        {
            int frames = chunk.Length / frameSize;
            var probs = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                probs[i] = scriptedProbs.Count > 0 ? scriptedProbs.Dequeue() : 0.0f;
            }

            return probs;
        });

        DateTimeOffset t = DateTimeOffset.UtcNow;

        // 10 silent frames with distinctive marker values (pre-roll keeps last 8: markers 3..10)
        for (int i = 1; i <= 10; i++)
        {
            scriptedProbs.Enqueue(0.05f);
            float[] frame = CreateMarkedFrame(frameSize, i * 0.01f);
            Assert.Empty(accumulator.Feed(frame, t));
        }

        // 10 speech frames (>= MinSpeechFrames=9)
        for (int i = 0; i < 10; i++)
        {
            scriptedProbs.Enqueue(0.85f);
            float[] frame = CreateMarkedFrame(frameSize, 0.5f);
            Assert.Empty(accumulator.Feed(frame, t));
        }

        Assert.True(accumulator.IsInSpeech);

        // 19 silent frames: still inside 20-frame hangover, should not emit yet
        for (int i = 0; i < 19; i++)
        {
            scriptedProbs.Enqueue(0.02f);
            Assert.Empty(accumulator.Feed(new float[frameSize], t));
        }

        // 20th silent frame completes the hangover and emits segment
        scriptedProbs.Enqueue(0.02f);
        IReadOnlyList<float[]> emitted = accumulator.Feed(new float[frameSize], t);

        Assert.Single(emitted);
        Assert.False(accumulator.IsInSpeech);

        float[] segment = emitted[0];
        // Pre-roll starts at marker 3 (0.03f) because PreRollFrames = 8 and we sent 1..10
        Assert.Equal(0.03f, segment[0], precision: 4);
        // Expected kept frames: 8 pre-roll + 10 speech + 6 trailing silence = 24 frames
        Assert.Equal(24 * frameSize, segment.Length);
    }

    [Fact]
    public void VadSpeechAccumulator_RejectsShortNoiseClicks()
    {
        const int frameSize = 512;
        var scriptedProbs = new Queue<float>();
        var accumulator = new VadSpeechAccumulator(chunk =>
        {
            int frames = chunk.Length / frameSize;
            var probs = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                probs[i] = scriptedProbs.Count > 0 ? scriptedProbs.Dequeue() : 0.0f;
            }

            return probs;
        });

        DateTimeOffset t = DateTimeOffset.UtcNow;

        // 4 frames (~128 ms) of click/pop (< MinSpeechFrames = 9)
        for (int i = 0; i < 4; i++)
        {
            scriptedProbs.Enqueue(0.90f);
            Assert.Empty(accumulator.Feed(CreateMarkedFrame(frameSize, 0.7f), t));
        }

        // 20 silent frames finalize & discard the click
        for (int i = 0; i < 20; i++)
        {
            scriptedProbs.Enqueue(0.01f);
            Assert.Empty(accumulator.Feed(new float[frameSize], t));
        }

        Assert.False(accumulator.IsInSpeech);
    }

    [Fact]
    public void VadSpeechAccumulator_SplitsOnMaxSegmentDuration()
    {
        const int frameSize = 512;
        var accumulator = new VadSpeechAccumulator(chunk =>
        {
            int frames = chunk.Length / frameSize;
            var probs = new float[frames];
            Array.Fill(probs, 0.90f);
            return probs;
        });

        DateTimeOffset t = DateTimeOffset.UtcNow;
        var emittedSegments = new List<float[]>();

        // Feed 437 continuous speech frames (default MaxSegmentFrames = 437 => ~14s)
        for (int i = 0; i < 437; i++)
        {
            emittedSegments.AddRange(accumulator.Feed(CreateMarkedFrame(frameSize, 0.25f), t));
        }

        Assert.Single(emittedSegments);
        Assert.Equal(437 * frameSize, emittedSegments[0].Length);
        Assert.False(accumulator.IsInSpeech);
    }

    [Fact]
    public void VadSpeechAccumulator_IdleTimeoutFlushesPendingSpeechAfterLoopbackSilenceGap()
    {
        const int frameSize = 512;
        var accumulator = new VadSpeechAccumulator(chunk =>
        {
            int frames = chunk.Length / frameSize;
            var probs = new float[frames];
            Array.Fill(probs, 0.85f);
            return probs;
        });

        DateTimeOffset start = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

        // 10 speech frames (~320 ms)
        for (int i = 0; i < 10; i++)
        {
            Assert.Empty(accumulator.Feed(CreateMarkedFrame(frameSize, 0.4f), start));
        }

        // After 500 ms (< 700 ms): should NOT flush yet
        Assert.Null(accumulator.CheckIdleTimeout(start.AddMilliseconds(500)));
        Assert.True(accumulator.IsInSpeech);

        // After 750 ms (> 700 ms): WASAPI loopback stopped firing -> flush speech!
        float[]? flushed = accumulator.CheckIdleTimeout(start.AddMilliseconds(750));
        Assert.NotNull(flushed);
        Assert.Equal(10 * frameSize, flushed!.Length);
        Assert.False(accumulator.IsInSpeech);
    }

    [Fact]
    public void VadSpeechAccumulator_ForceFlushEmitsMidSentenceSpeechAbove160Ms()
    {
        const int frameSize = 512;
        var accumulator = new VadSpeechAccumulator(chunk =>
        {
            int frames = chunk.Length / frameSize;
            var probs = new float[frames];
            Array.Fill(probs, 0.80f);
            return probs;
        });

        DateTimeOffset now = DateTimeOffset.UtcNow;

        // 3 frames (~96 ms < 160 ms): ForceFlush should discard tiny noise
        for (int i = 0; i < 3; i++)
        {
            accumulator.Feed(CreateMarkedFrame(frameSize, 0.2f), now);
        }

        Assert.Null(accumulator.ForceFlush());

        // 6 frames (~192 ms > 160 ms, even though < MinSpeechFrames=9): ForceFlush emits immediately!
        for (int i = 0; i < 6; i++)
        {
            accumulator.Feed(CreateMarkedFrame(frameSize, 0.3f), now);
        }

        float[]? flushed = accumulator.ForceFlush();
        Assert.NotNull(flushed);
        Assert.Equal(6 * frameSize, flushed!.Length);
        Assert.False(accumulator.IsInSpeech);
    }

    // --- EnergySpeechVad, Pcm16WavEncoder, WhisperHallucinationFilter Tests ---

    [Fact]
    public void EnergySpeechVad_ScoresSilenceLow_AndSpeechToneHigh_WithAccumulator()
    {
        var vad = new EnergySpeechVad(isLoopback: true);
        const int frameSize = EnergySpeechVad.DefaultFrameSize;

        // 10 frames of silence -> probabilities stay near 0
        var silence = new float[10 * frameSize];
        float[] silenceScores = vad.ScoreFrames(silence);
        Assert.Equal(10, silenceScores.Length);
        Assert.All(silenceScores, s => Assert.InRange(s, 0.0f, 0.2f));

        // 15 frames of speech-band 440 Hz tone at 0.2 amplitude -> high probabilities
        var speech = new float[15 * frameSize];
        for (int i = 0; i < speech.Length; i++)
        {
            speech[i] = 0.2f * MathF.Sin(2.0f * MathF.PI * 440.0f * i / 16_000.0f);
        }

        float[] speechScores = vad.ScoreFrames(speech);
        Assert.Equal(15, speechScores.Length);
        Assert.True(speechScores[^1] >= 0.7f, $"Expected high VAD score on speech tone, got {speechScores[^1]}");

        // Integrates cleanly with VadSpeechAccumulator to emit a complete speech segment after hangover
        vad.Reset();
        var options = new VadOptions(
            FrameSizeSamples: frameSize,
            PreRollFrames: 2,
            SpeechStartThreshold: 0.50f,
            SpeechContinueThreshold: 0.32f,
            SilenceHangoverFrames: 5,
            MinSpeechFrames: 4);
        var accumulator = new VadSpeechAccumulator(vad.ScoreFrames, options);
        var now = DateTimeOffset.UtcNow;

        Assert.Empty(accumulator.Feed(silence, now));
        Assert.Empty(accumulator.Feed(speech, now.AddMilliseconds(300)));
        IReadOnlyList<float[]> emitted = accumulator.Feed(new float[10 * frameSize], now.AddMilliseconds(700));
        Assert.Single(emitted);
        Assert.True(emitted[0].Length >= 10 * frameSize);
    }

    [Fact]
    public void Pcm16WavEncoder_ProducesValidRiffWaveHeaderAndSamples()
    {
        var samples = new[] { 0.0f, 1.0f, -1.0f, 0.5f, float.NaN, 2.0f };
        byte[] wav = Pcm16WavEncoder.Encode(samples, sampleRate: 16_000);

        Assert.Equal(44 + samples.Length * 2, wav.Length);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal("WAVE", System.Text.Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal("fmt ", System.Text.Encoding.ASCII.GetString(wav, 12, 4));
        Assert.Equal("data", System.Text.Encoding.ASCII.GetString(wav, 36, 4));

        int sampleRate = BitConverter.ToInt32(wav, 24);
        short bitsPerSample = BitConverter.ToInt16(wav, 34);
        int dataLen = BitConverter.ToInt32(wav, 40);

        Assert.Equal(16_000, sampleRate);
        Assert.Equal(16, bitsPerSample);
        Assert.Equal(samples.Length * 2, dataLen);

        Assert.Equal(0, BitConverter.ToInt16(wav, 44));
        Assert.Equal(short.MaxValue, BitConverter.ToInt16(wav, 46));
        Assert.Equal(short.MinValue, BitConverter.ToInt16(wav, 48));
        Assert.Equal(0, BitConverter.ToInt16(wav, 52)); // NaN -> 0
        Assert.Equal(short.MaxValue, BitConverter.ToInt16(wav, 54)); // clamped +2.0 -> MaxValue
    }

    [Fact]
    public void WhisperHallucinationFilter_DropsCommonArtifacts_AndKeepsRealSpeech()
    {
        Assert.True(WhisperHallucinationFilter.IsLikelyHallucination("Дякую за перегляд."));
        Assert.True(WhisperHallucinationFilter.IsLikelyHallucination("Thank you for watching!"));
        Assert.True(WhisperHallucinationFilter.IsLikelyHallucination("[Музика]"));
        Assert.True(WhisperHallucinationFilter.IsLikelyHallucination("Субтитри зробив DimaTorzok"));
        Assert.True(WhisperHallucinationFilter.IsLikelyHallucination("   "));

        Assert.False(WhisperHallucinationFilter.IsLikelyHallucination("Поясніть різницю між TCP та UDP."));
        Assert.False(WhisperHallucinationFilter.IsLikelyHallucination("Що таке індекс B-Tree у PostgreSQL?"));
    }

    private static float[] CreateMarkedFrame(int frameSize, float marker)
    {
        var frame = new float[frameSize];
        Array.Fill(frame, marker);
        return frame;
    }
}
