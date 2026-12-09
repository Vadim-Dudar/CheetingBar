using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using CheetingBar.Core.Audio;
using CheetingBar.Core.Models;
using CheetingBar.Core.Native;
using NAudio.Wave;

namespace CheetingBar.Tests;

/// <summary>
/// Adversarial / boundary / fuzz-style tests for the audio hot path:
/// AudioResampler, EnergySpeechVad, VadSpeechAccumulator, Pcm16WavEncoder,
/// WhisperHallucinationFilter. All tests are deterministic (fixed seeds, no sleeps).
/// </summary>
public sealed class AdversarialAudioTests
{
    // ------------------------------------------------------------------
    // AudioResampler
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(44_100, 2, true)]
    [InlineData(48_000, 2, true)]
    [InlineData(8_000, 1, true)]
    [InlineData(11_025, 1, true)]
    public void AudioResampler_StreamingIsChunkSplitInvariant(int rate, int channels, bool isFloat)
    {
        var rng = new Random(1234 + rate + channels);
        const int frames = 9_000;
        byte[] bytes;
        WaveFormat format;

        if (isFloat)
        {
            var interleaved = new float[frames * channels];
            for (int i = 0; i < interleaved.Length; i++)
            {
                interleaved[i] = (float)(rng.NextDouble() * 1.8 - 0.9);
            }

            bytes = MemoryMarshal.AsBytes(interleaved.AsSpan()).ToArray();
            format = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);
        }
        else
        {
            var pcm = new short[frames * channels];
            for (int i = 0; i < pcm.Length; i++)
            {
                pcm[i] = (short)rng.Next(short.MinValue, short.MaxValue);
            }

            bytes = MemoryMarshal.AsBytes(pcm.AsSpan()).ToArray();
            format = new WaveFormat(rate, 16, channels);
        }

        float[] reference = new AudioResampler().Process(bytes, bytes.Length, format);

        // Real WASAPI callbacks are always whole frames; keep chunks frame-aligned.
        int frameBytes = channels * (isFloat ? sizeof(float) : sizeof(short));
        var streamed = new AudioResampler();
        var collected = new List<float>();
        int offset = 0;
        while (offset < bytes.Length)
        {
            int size = Math.Min(frameBytes * rng.Next(1, 500), bytes.Length - offset);
            collected.AddRange(streamed.Process(bytes.AsSpan(offset, size), format));
            offset += size;
        }

        Assert.Equal(reference.Length, collected.Count);
        for (int i = 0; i < reference.Length; i++)
        {
            Assert.Equal(reference[i], collected[i], precision: 5);
        }
    }

    [Theory]
    [InlineData(8_000, 1, 16)]
    [InlineData(11_025, 2, 16)]
    [InlineData(16_000, 1, 32)]
    [InlineData(22_050, 2, 32)]
    [InlineData(44_100, 2, 16)]
    [InlineData(48_000, 3, 32)]
    [InlineData(96_000, 6, 32)]
    [InlineData(192_000, 8, 16)]
    [InlineData(44_100, 1, 24)]
    [InlineData(16_000, 2, 24)]
    public void AudioResampler_OutputIsAlwaysFiniteAndClamped_ForSupportedFormats(
        int rate, int channels, int bits)
    {
        var rng = new Random(rate ^ (channels << 8) ^ bits);
        int bytesPerSample = bits / 8;
        byte[] raw = new byte[channels * bytesPerSample * 4_096];
        rng.NextBytes(raw);

        var format = bits == 32 && rate == 16_000 && channels == 1
            ? WaveFormat.CreateIeeeFloatWaveFormat(rate, channels)
            : new WaveFormat(rate, bits, channels);

        float[] output = AudioResampler.To16kMono(raw, raw.Length, format);

        Assert.All(output, sample =>
        {
            Assert.True(float.IsFinite(sample), "resampler produced non-finite sample");
            Assert.InRange(sample, -1f, 1f);
        });
    }

    [Fact]
    public void AudioResampler_HandlesEmptyTruncatedAndInvalidBuffers()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(44_100, 2);

        Assert.Empty(AudioResampler.To16kMono(Array.Empty<byte>(), 0, format));
        Assert.Empty(AudioResampler.To16kMono(new byte[7], 100, format)); // less than one frame
        Assert.Empty(AudioResampler.To16kMono(new byte[8], -5, format));  // negative count

        Assert.Throws<ArgumentNullException>(() => AudioResampler.To16kMono((byte[])null!, 0, format));
        Assert.Throws<ArgumentNullException>(() => AudioResampler.To16kMono(new byte[4], 4, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => AudioResampler.ResampleMonoTo16k(new float[10], 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => AudioResampler.DownmixFloatToMono(new float[10], 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => AudioResampler.DownmixFloatToMono(new float[10], 9));

        var eightBit = new WaveFormat(16_000, 8, 1);
        Assert.Throws<NotSupportedException>(() => AudioResampler.To16kMono(new byte[16], 16, eightBit));
    }

    [Fact]
    public void AudioResampler_StreamingAtTargetRate_PassesThroughAndIsRepeatable()
    {
        var resampler = new AudioResampler();
        var format = WaveFormat.CreateIeeeFloatWaveFormat(16_000, 1);
        byte[] bytes = MemoryMarshal.AsBytes(new[] { 0.1f, 0.2f, 0.3f }.AsSpan()).ToArray();

        var first = resampler.Process(bytes, bytes.Length, format);
        var second = resampler.Process(bytes, bytes.Length, format);

        Assert.Equal(new[] { 0.1f, 0.2f, 0.3f }, first);
        Assert.Equal(first, second);
    }

    [Fact]
    public void AudioResampler_Decodes24BitPcmSignCorrectly()
    {
        // -8388608 (min) and +8388607 (max) in 24-bit little-endian
        byte[] raw = { 0x00, 0x00, 0x80, 0xFF, 0xFF, 0x7F };
        var format = new WaveFormat(16_000, 24, 1);

        float[] output = AudioResampler.To16kMono(raw, raw.Length, format);

        Assert.Equal(2, output.Length);
        Assert.Equal(-1f, output[0]);
        Assert.InRange(output[1], 0.999f, 1f);
    }

    [Fact]
    public void AudioResampler_Decodes32BitIntPcmAndAveragesChannels()
    {
        int[] samples = { int.MinValue, int.MaxValue, 0, 0 };
        byte[] raw = MemoryMarshal.AsBytes(samples.AsSpan()).ToArray();
        var format = new WaveFormat(16_000, 32, 2);

        float[] output = AudioResampler.To16kMono(raw, raw.Length, format);

        Assert.Equal(2, output.Length);
        Assert.Equal(0f, output[0], precision: 5); // (-1 + 1) / 2
        Assert.Equal(0f, output[1], precision: 5);
    }

    [Fact]
    public void AudioResampler_DownmixSanitizesNonFiniteAndClamps()
    {
        float[] interleaved = { 1f, -1f, float.NaN, 0.5f, 5f, -5f };
        float[] mono = AudioResampler.DownmixFloatToMono(interleaved, 2);

        Assert.Equal(3, mono.Length);
        Assert.Equal(0f, mono[0], precision: 5);
        Assert.Equal(0.25f, mono[1], precision: 5);
        Assert.Equal(0f, mono[2], precision: 5);
    }

    // ------------------------------------------------------------------
    // EnergySpeechVad
    // ------------------------------------------------------------------

    [Fact]
    public void EnergySpeechVad_ResetMakesScoringDeterministic()
    {
        var vad = new EnergySpeechVad(isLoopback: true);
        var input = Tone(seconds: 1, frequency: 300, amplitude: 0.2f);

        float[] first = vad.ScoreFrames(input);
        vad.Reset();
        float[] second = vad.ScoreFrames(input);

        Assert.Equal(first, second);
    }

    [Fact]
    public void EnergySpeechVad_NonFiniteSamplesProduceFiniteScoresInRange()
    {
        var vad = new EnergySpeechVad(isLoopback: false);
        var input = new float[EnergySpeechVad.DefaultFrameSize * 5];
        for (int i = 0; i < input.Length; i++)
        {
            input[i] = (i % 3) switch
            {
                0 => float.NaN,
                1 => float.PositiveInfinity,
                _ => float.NegativeInfinity
            };
        }

        float[] scores = vad.ScoreFrames(input);

        Assert.Equal(5, scores.Length);
        Assert.All(scores, s =>
        {
            Assert.True(float.IsFinite(s));
            Assert.InRange(s, 0f, 1f);
        });
    }

    [Fact]
    public void EnergySpeechVad_IgnoresPartialTrailingFrame()
    {
        var vad = new EnergySpeechVad(isLoopback: true);
        int n = EnergySpeechVad.DefaultFrameSize * 2 + EnergySpeechVad.DefaultFrameSize / 2;

        float[] scores = vad.ScoreFrames(new float[n]);

        Assert.Equal(2, scores.Length);
    }

    [Fact]
    public void EnergySpeechVad_ConstantDcOffsetDoesNotLookLikeSpeech()
    {
        var vad = new EnergySpeechVad(isLoopback: true);
        var dc = new float[EnergySpeechVad.DefaultFrameSize * 10];
        Array.Fill(dc, 0.5f);

        float[] scores = vad.ScoreFrames(dc);

        // The high-pass filter removes DC: after the initial transient + smoothing release
        // the scores must decay to silence and never stay speech-like.
        Assert.True(scores[^1] < 0.01f, $"DC offset kept a speech-like score: {scores[^1]}");
        Assert.All(scores.Skip(5), s => Assert.InRange(s, 0f, 0.05f));
        for (int i = 2; i < scores.Length; i++)
        {
            Assert.True(scores[i] <= scores[i - 1] + 1e-6f, "DC score must be monotonically decaying");
        }
    }

    [Fact]
    public void EnergySpeechVad_ParallelScoringDoesNotThrowAndStaysFinite()
    {
        var vad = new EnergySpeechVad(isLoopback: false);
        var input = Tone(seconds: 1, frequency: 440, amplitude: 0.3f);

        var results = new ConcurrentBag<float[]>();
        Parallel.For(0, 16, _ => results.Add(vad.ScoreFrames(input)));

        Assert.Equal(16, results.Count);
        Assert.All(results, r => Assert.All(r, s => Assert.True(float.IsFinite(s) && s is >= 0f and <= 1f)));
    }

    // ------------------------------------------------------------------
    // VadSpeechAccumulator
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(8, false)]
    [InlineData(9, true)]
    public void VadSpeechAccumulator_RequiresMinSpeechFrames(int speechFrames, bool expectSegment)
    {
        const int frameSize = 512;
        var probs = new Queue<float>();
        for (int i = 0; i < speechFrames; i++)
        {
            probs.Enqueue(0.9f);
        }

        for (int i = 0; i < 5; i++)
        {
            probs.Enqueue(0f);
        }

        var accumulator = new VadSpeechAccumulator(Scripted(probs, frameSize), new VadOptions(
            FrameSizeSamples: frameSize,
            PreRollFrames: 0,
            SilenceHangoverFrames: 5,
            MinSpeechFrames: 9,
            MaxTrailingSilenceFrames: 5));

        var emitted = new List<float[]>();
        var now = DateTimeOffset.UtcNow;
        for (int i = 0; i < speechFrames + 5; i++)
        {
            emitted.AddRange(accumulator.Feed(new float[frameSize], now));
        }

        Assert.Equal(expectSegment ? 1 : 0, emitted.Count);
    }

    [Theory]
    [InlineData(19, 0)]
    [InlineData(20, 1)]
    public void VadSpeechAccumulator_SilenceHangoverBoundary(int silenceFrames, int expectedSegments)
    {
        const int frameSize = 512;
        var probs = new Queue<float>();
        for (int i = 0; i < 10; i++)
        {
            probs.Enqueue(0.9f);
        }

        for (int i = 0; i < silenceFrames; i++)
        {
            probs.Enqueue(0f);
        }

        var accumulator = new VadSpeechAccumulator(Scripted(probs, frameSize), new VadOptions(
            FrameSizeSamples: frameSize,
            PreRollFrames: 0,
            SilenceHangoverFrames: 20,
            MinSpeechFrames: 9,
            MaxTrailingSilenceFrames: 6));

        var emitted = new List<float[]>();
        var now = DateTimeOffset.UtcNow;
        for (int i = 0; i < 10 + silenceFrames; i++)
        {
            emitted.AddRange(accumulator.Feed(new float[frameSize], now));
        }

        Assert.Equal(expectedSegments, emitted.Count);
        if (expectedSegments == 1)
        {
            // 10 speech + 20 silence - 14 trimmed = 16 frames
            Assert.Equal(16 * frameSize, emitted[0].Length);
        }
    }

    [Fact]
    public void VadSpeechAccumulator_SplitsAtMaxSegmentFrames_AndCanStartANewSegment()
    {
        const int frameSize = 512;
        var accumulator = new VadSpeechAccumulator(
            chunk => Enumerable.Repeat(0.9f, chunk.Length / frameSize).ToArray(),
            new VadOptions(
                FrameSizeSamples: frameSize,
                PreRollFrames: 0,
                MinSpeechFrames: 2,
                MaxSegmentFrames: 10));

        var emitted = new List<float[]>();
        var now = DateTimeOffset.UtcNow;
        for (int i = 0; i < 10; i++)
        {
            emitted.AddRange(accumulator.Feed(new float[frameSize], now));
        }

        Assert.Single(emitted);
        Assert.Equal(10 * frameSize, emitted[0].Length);
        Assert.False(accumulator.IsInSpeech);

        emitted.AddRange(accumulator.Feed(new float[frameSize], now));
        Assert.Single(emitted);
        Assert.True(accumulator.IsInSpeech);
    }

    [Fact]
    public void VadSpeechAccumulator_KeepsConfiguredPreRoll()
    {
        const int frameSize = 512;
        var probs = new Queue<float>();
        for (int i = 0; i < 3; i++)
        {
            probs.Enqueue(0f);
        }

        for (int i = 0; i < 3; i++)
        {
            probs.Enqueue(0.9f);
        }

        for (int i = 0; i < 3; i++)
        {
            probs.Enqueue(0f);
        }

        var accumulator = new VadSpeechAccumulator(Scripted(probs, frameSize), new VadOptions(
            FrameSizeSamples: frameSize,
            PreRollFrames: 2,
            SilenceHangoverFrames: 3,
            MinSpeechFrames: 2,
            MaxTrailingSilenceFrames: 0));

        var emitted = new List<float[]>();
        var now = DateTimeOffset.UtcNow;
        for (int i = 0; i < 9; i++)
        {
            var frame = new float[frameSize];
            Array.Fill(frame, 0.01f * (i + 1));
            emitted.AddRange(accumulator.Feed(frame, now));
        }

        Assert.Single(emitted);
        // pre-roll keeps the last two silence frames (markers 0.02, 0.03)
        Assert.Equal(0.02f, emitted[0][0], precision: 4);
        Assert.Equal(0.03f, emitted[0][frameSize], precision: 4);
    }

    [Fact]
    public void VadSpeechAccumulator_HandlesMalformedScorerOutputWithoutThrowing()
    {
        var outputs = new Queue<float[]>(new[]
        {
            Array.Empty<float>(),
            new[] { float.NaN, float.PositiveInfinity },
            new[] { 0.9f },
            Enumerable.Repeat(0.9f, 1_000).ToArray()
        });

        var accumulator = new VadSpeechAccumulator(
            _ => outputs.Count > 0 ? outputs.Dequeue() : null!);

        var now = DateTimeOffset.UtcNow;
        for (int i = 0; i < 4; i++)
        {
            var emitted = accumulator.Feed(new float[512 * 3], now);
            Assert.All(emitted, segment => Assert.All(segment, s => Assert.True(float.IsFinite(s))));
        }
    }

    [Fact]
    public async Task VadSpeechAccumulator_ParallelFeedsNeverTearFrames()
    {
        const int frameSize = 512;
        var accumulator = new VadSpeechAccumulator(
            chunk =>
            {
                var probs = new float[chunk.Length / frameSize];
                for (int i = 0; i < probs.Length; i++)
                {
                    probs[i] = chunk[i * frameSize] >= 0.5f ? 0.9f : 0f;
                }

                return probs;
            },
            new VadOptions(
                FrameSizeSamples: frameSize,
                PreRollFrames: 0,
                SilenceHangoverFrames: 2,
                MinSpeechFrames: 2,
                MaxTrailingSilenceFrames: 0));

        var segments = new ConcurrentBag<float[]>();
        var tasks = Enumerable.Range(0, 8).Select(t => Task.Run(() =>
        {
            var rng = new Random(t);
            var now = DateTimeOffset.UtcNow;
            for (int i = 0; i < 200; i++)
            {
                bool speech = rng.NextDouble() < 0.6;
                var frame = new float[frameSize];
                Array.Fill(frame, speech ? 0.6f + (float)rng.NextDouble() * 0.3f : 0.001f);
                foreach (var segment in accumulator.Feed(frame, now))
                {
                    segments.Add(segment);
                }
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        foreach (var segment in segments)
        {
            Assert.Equal(0, segment.Length % frameSize);
            for (int offset = 0; offset < segment.Length; offset += frameSize)
            {
                float first = segment[offset];
                for (int j = 0; j < frameSize; j++)
                {
                    Assert.Equal(first, segment[offset + j]);
                }
            }
        }
    }

    [Fact]
    public void VadSpeechAccumulator_EmptyFeedAndIdleTimeoutWithoutSpeechAreNoOps()
    {
        var accumulator = new VadSpeechAccumulator(chunk => new float[chunk.Length / 512]);
        Assert.Empty(accumulator.Feed(ReadOnlySpan<float>.Empty, DateTimeOffset.UtcNow));
        Assert.Null(accumulator.CheckIdleTimeout(DateTimeOffset.UtcNow.AddHours(1)));
        Assert.Null(accumulator.ForceFlush());
    }

    // ------------------------------------------------------------------
    // Pcm16WavEncoder
    // ------------------------------------------------------------------

    [Fact]
    public void Pcm16WavEncoder_EmptySamplesStillProducesAValidRiffHeader()
    {
        byte[] wav = Pcm16WavEncoder.Encode(ReadOnlySpan<float>.Empty, sampleRate: 8_000);

        Assert.Equal(44, wav.Length);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal(36, BitConverter.ToInt32(wav, 4));
        Assert.Equal(8_000, BitConverter.ToInt32(wav, 24));
        Assert.Equal(0, BitConverter.ToInt32(wav, 40));
    }

    [Fact]
    public void Pcm16WavEncoder_HeaderMatchesOddSampleCounts()
    {
        byte[] wav = Pcm16WavEncoder.Encode(new[] { 0.1f, 0.2f, 0.3f }, sampleRate: 8_000);

        Assert.Equal(44 + 6, wav.Length);
        Assert.Equal(8_000 * 1 * 2, BitConverter.ToInt32(wav, 28)); // byte rate
        Assert.Equal(2, BitConverter.ToInt16(wav, 32));             // block align
        Assert.Equal(6, BitConverter.ToInt32(wav, 40));             // data length
    }

    [Fact]
    public void Pcm16WavEncoder_RejectsInvalidSampleRate()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Pcm16WavEncoder.Encode(new float[1], 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Pcm16WavEncoder.Encode(new float[1], -16_000));
    }

    [Fact]
    public void Pcm16WavEncoder_ClampsAndSanitizesOutOfRangeSamples()
    {
        byte[] wav = Pcm16WavEncoder.Encode(new[]
        {
            float.NaN, float.PositiveInfinity, float.NegativeInfinity, 2f, -2f, 0.5f
        });

        Assert.Equal(0, BitConverter.ToInt16(wav, 44));
        Assert.Equal(0, BitConverter.ToInt16(wav, 46));
        Assert.Equal(0, BitConverter.ToInt16(wav, 48));
        Assert.Equal(short.MaxValue, BitConverter.ToInt16(wav, 50));
        Assert.Equal(short.MinValue, BitConverter.ToInt16(wav, 52));
        Assert.InRange(BitConverter.ToInt16(wav, 54), 16_383, 16_384);
    }

    // ------------------------------------------------------------------
    // WhisperHallucinationFilter
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[Music]")]
    [InlineData("(Музика)")]
    [InlineData("[BLANK_AUDIO]")]
    [InlineData("Thank you for watching!")]
    [InlineData("  thank you  ")]
    [InlineData("СУБТИТРИ ЗРОБИВ Dima")]
    [InlineData("Продолжение следует.")]
    [InlineData("music")]
    [InlineData("MUSIC")]
    [InlineData("amara.org")]
    [InlineData("you")]
    [InlineData("you.")]
    [InlineData("Дякую за перегляд!")]
    [InlineData("Gracias.")]
    [InlineData("¡Gracias por ver el video!")]
    [InlineData("¿Qué tal?")]
    [InlineData("Sí, claro.")]
    [InlineData("Muchas gracias por su atención.")]
    [InlineData("Merci beaucoup")]
    [InlineData("Vielen Dank")]
    [InlineData("Dziękuję bardzo")]
    [InlineData("ありがとうございました")]
    [InlineData("감사합니다")]
    [InlineData("Это было очень быстро")]
    [InlineData("так так так так так так")]
    [InlineData("Розмова українською мовою з англійськими словами, термінами та абревіатурами: API, HTTP, SQL, REST, JSON, TCP, UDP, Git, Docker, CI/CD.")]
    public void WhisperHallucinationFilter_DropsKnownArtifacts(string? text)
    {
        Assert.True(WhisperHallucinationFilter.IsLikelyHallucination(text));
    }

    [Theory]
    [InlineData("Поясніть різницю між TCP та UDP.")]
    [InlineData("I like music theory a lot")]
    [InlineData("Дякую за гарне питання, продовжимо.")]
    [InlineData("you should use a hash map here")]
    [InlineData("індекс B-Tree у PostgreSQL")]
    [InlineData("Що таке C# 12 primary constructor?")]
    [InlineData("Розкажи про рівні ізоляції транзакцій")]
    [InlineData("REST API HTTP JSON CI/CD")]
    [InlineData("Поясни як працює OAuth2 і JWT токен у Kubernetes")]
    [InlineData("What is the time complexity of quicksort?")]
    public void WhisperHallucinationFilter_KeepsRealSpeech(string text)
    {
        Assert.False(WhisperHallucinationFilter.IsLikelyHallucination(text));
    }

    [Fact]
    public void CleanTranscriptText_CollapsesNewlinesAndRepeatedSpaces()
    {
        Assert.Equal(
            "Поясніть різницю між TCP та UDP.",
            DualAudioCaptureService.CleanTranscriptText("  Поясніть\r\n  різницю   між\tTCP та UDP.  "));
    }

    // ------------------------------------------------------------------
    // SttSegmentBatchQueue & LiveVadOptions (Rate-Limit Protection)
    // ------------------------------------------------------------------

    [Fact]
    public void SttSegmentBatchQueue_MergesConsecutiveSameSpeakerWithSilenceGap()
    {
        var queue = new SttSegmentBatchQueue(silenceGapSamples: 4, maxBatchedSamples: 100);

        queue.Enqueue(SpeakerChannel.Teacher, new[] { 0.1f, 0.2f, 0.3f });
        queue.Enqueue(SpeakerChannel.Teacher, new[] { 0.4f, 0.5f });

        Assert.Equal(1, queue.PendingBatchCount);
        Assert.True(queue.TryDequeue(out var batch));
        Assert.Equal(SpeakerChannel.Teacher, batch.Channel);
        Assert.Equal(2, batch.SourceSegmentCount);
        Assert.Equal(new[] { 0.1f, 0.2f, 0.3f, 0f, 0f, 0f, 0f, 0.4f, 0.5f }, batch.Audio);
        Assert.False(queue.HasPending);
    }

    [Fact]
    public void SttSegmentBatchQueue_SeparatesDifferentSpeakersAndEnforcesMaxLength()
    {
        var queue = new SttSegmentBatchQueue(silenceGapSamples: 2, maxBatchedSamples: 10);

        queue.Enqueue(SpeakerChannel.Teacher, new[] { 1f, 2f, 3f });
        queue.Enqueue(SpeakerChannel.User, new[] { 4f, 5f });
        queue.Enqueue(SpeakerChannel.User, new[] { 6f, 7f }); // fits: 2 + 2 + 2 = 6 <= 10
        queue.Enqueue(SpeakerChannel.User, new[] { 8f, 9f, 10f }); // overflows: 6 + 2 + 3 = 11 > 10 -> new batch

        Assert.Equal(3, queue.PendingBatchCount);

        Assert.True(queue.TryDequeue(out var first));
        Assert.Equal(SpeakerChannel.Teacher, first.Channel);
        Assert.Equal(1, first.SourceSegmentCount);
        Assert.Equal(new[] { 1f, 2f, 3f }, first.Audio);

        Assert.True(queue.TryDequeue(out var second));
        Assert.Equal(SpeakerChannel.User, second.Channel);
        Assert.Equal(2, second.SourceSegmentCount);
        Assert.Equal(new[] { 4f, 5f, 0f, 0f, 6f, 7f }, second.Audio);

        Assert.True(queue.TryDequeue(out var third));
        Assert.Equal(SpeakerChannel.User, third.Channel);
        Assert.Equal(1, third.SourceSegmentCount);
        Assert.Equal(new[] { 8f, 9f, 10f }, third.Audio);
    }

    [Fact]
    public void DualAudioCaptureService_LiveVadOptionsUseDoubledIntervalsAndPacing()
    {
        var vad = DualAudioCaptureService.LiveVadOptions;

        Assert.Equal(28, vad.SilenceHangoverFrames);
        Assert.Equal(960, vad.IdleTimeoutMs);
        Assert.Equal(875, vad.MaxSegmentFrames);
        Assert.Equal(15, vad.MinSpeechFrames);
        Assert.Equal(TimeSpan.FromSeconds(3), DualAudioCaptureService.MinSttRequestInterval);
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static Func<float[], float[]> Scripted(Queue<float> probs, int frameSize) => chunk =>
    {
        int frames = chunk.Length / frameSize;
        var result = new float[frames];
        for (int i = 0; i < frames; i++)
        {
            result[i] = probs.Count > 0 ? probs.Dequeue() : 0f;
        }

        return result;
    };

    private static float[] Tone(int seconds, float frequency, float amplitude)
    {
        const int rate = 16_000;
        var samples = new float[rate * seconds];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = amplitude * MathF.Sin(2f * MathF.PI * frequency * i / rate);
        }

        return samples;
    }
}
