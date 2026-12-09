using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CheetingBar.Core.Audio;
using CheetingBar.Core.Bridge;
using CheetingBar.Core.Models;
using CheetingBar.Core.Native;
using CheetingBar.Core.Transcript;
using NAudio.Wave;
using Xunit.Abstractions;

namespace CheetingBar.Tests;

/// <summary>
/// Deterministic throughput / hot-path budget tests. Ceilings are intentionally
/// generous (several times the measured value on a modern x64 laptop) so they catch
/// algorithmic regressions (e.g. accidental O(n^2)) without being flaky.
/// Timings are printed for every run.
/// </summary>
[Trait("Category", "Performance")]
public sealed class PerformanceTests
{
    private readonly ITestOutputHelper _output;

    public PerformanceTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void AudioResampler_60sOf48kStereo_UnderBudget()
    {
        const int rate = 48_000;
        const int channels = 2;
        var rng = new Random(42);
        var interleaved = new float[rate * channels * 60];
        for (int i = 0; i < interleaved.Length; i++)
        {
            interleaved[i] = (float)(rng.NextDouble() * 2 - 1);
        }

        byte[] bytes = MemoryMarshal.AsBytes(interleaved.AsSpan()).ToArray();
        var format = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);

        // Warm up JIT once.
        _ = AudioResampler.To16kMono(bytes.AsSpan(0, 4_000), format);

        var sw = Stopwatch.StartNew();
        float[] output = AudioResampler.To16kMono(bytes, format);
        sw.Stop();

        _output.WriteLine($"AudioResampler 60s 48k stereo -> 16k mono: {sw.ElapsedMilliseconds} ms ({output.Length} samples)");
        Assert.Equal(16_000 * 60, output.Length);
        Assert.True(sw.ElapsedMilliseconds < 2_000, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void EnergySpeechVad_60s_UnderBudget()
    {
        var vad = new EnergySpeechVad(isLoopback: true);
        var input = new float[16_000 * 60];
        for (int i = 0; i < input.Length; i++)
        {
            input[i] = 0.2f * MathF.Sin(2f * MathF.PI * 440f * i / 16_000f);
        }

        vad.ScoreFrames(input.AsSpan(0, 51_200).ToArray());

        var sw = Stopwatch.StartNew();
        float[] scores = vad.ScoreFrames(input);
        sw.Stop();

        _output.WriteLine($"EnergySpeechVad 60s: {sw.ElapsedMilliseconds} ms ({scores.Length} frames)");
        Assert.Equal(input.Length / EnergySpeechVad.DefaultFrameSize, scores.Length);
        Assert.True(sw.ElapsedMilliseconds < 2_000, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void VadSpeechAccumulator_60s_UnderBudget()
    {
        var accumulator = new VadSpeechAccumulator(
            chunk => Enumerable.Repeat(0.5f, chunk.Length / 512).ToArray());
        var frames = new float[16_000 * 60];
        var now = DateTimeOffset.UtcNow;

        accumulator.Feed(frames.AsSpan(0, 16_000), now);

        var sw = Stopwatch.StartNew();
        int emitted = 0;
        for (int offset = 0; offset < frames.Length; offset += 4_096)
        {
            emitted += accumulator.Feed(frames.AsSpan(offset, Math.Min(4_096, frames.Length - offset)), now).Count;
        }

        sw.Stop();
        _output.WriteLine($"VadSpeechAccumulator 60s: {sw.ElapsedMilliseconds} ms ({emitted} segments)");
        Assert.True(sw.ElapsedMilliseconds < 2_000, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Pcm16WavEncoder_60s_UnderBudget()
    {
        var samples = new float[16_000 * 60];
        _ = Pcm16WavEncoder.Encode(samples.AsSpan(0, 1_600));

        var sw = Stopwatch.StartNew();
        byte[] wav = Pcm16WavEncoder.Encode(samples);
        sw.Stop();

        _output.WriteLine($"Pcm16WavEncoder 60s: {sw.ElapsedMilliseconds} ms ({wav.Length} bytes)");
        Assert.Equal(44 + samples.Length * 2, wav.Length);
        Assert.True(sw.ElapsedMilliseconds < 500, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void WhisperHallucinationFilter_1MbText_UnderBudget()
    {
        string text = string.Concat(Enumerable.Repeat(
            "Поясніть різницю між TCP та UDP, будь ласка. ", 1_000_000 / 43));

        _ = WhisperHallucinationFilter.IsLikelyHallucination("warmup");

        var sw = Stopwatch.StartNew();
        bool result = WhisperHallucinationFilter.IsLikelyHallucination(text);
        sw.Stop();

        _output.WriteLine($"WhisperHallucinationFilter {text.Length} chars: {sw.ElapsedMilliseconds} ms");
        Assert.False(result);
        Assert.True(sw.ElapsedMilliseconds < 1_000, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void EchoTranscriptFilter_100kVs100k_UnderBudget()
    {
        string teacher = string.Concat(Enumerable.Repeat("поясни різницю між протоколами ", 100_000 / 31));
        string user = teacher[..50_000] + " інший хвіст";

        _ = EchoTranscriptFilter.IsEchoOf("warmup", "warmup");

        var sw = Stopwatch.StartNew();
        bool echo = EchoTranscriptFilter.IsEchoOf(user, teacher);
        sw.Stop();

        _output.WriteLine($"EchoTranscriptFilter 100k x 100k: {sw.ElapsedMilliseconds} ms (echo={echo})");
        Assert.True(sw.ElapsedMilliseconds < 2_000, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void ThinkTagStreamFilter_20kSmallDeltas_UnderBudget()
    {
        var filter = new ThinkTagStreamFilter();
        const string delta = "токен ";

        for (int i = 0; i < 100; i++)
        {
            filter.ProcessDelta(delta);
        }

        var sw = Stopwatch.StartNew();
        int visible = 0;
        for (int i = 0; i < 20_000; i++)
        {
            visible += filter.ProcessDelta(delta).Length;
        }

        sw.Stop();
        _output.WriteLine($"ThinkTagStreamFilter 20k deltas: {sw.ElapsedMilliseconds} ms ({visible} visible chars)");
        Assert.True(sw.ElapsedMilliseconds < 2_000, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task LlmBridge_20kSseChunks_UnderBudget()
    {
        const int chunks = 20_000;
        var sse = new StringBuilder(chunks * 60);
        for (int i = 0; i < chunks; i++)
        {
            sse.Append("data: {\"choices\":[{\"delta\":{\"content\":\"token-\"}}]}\n");
        }

        sse.Append("data: [DONE]\n");
        string payload = sse.ToString();

        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(TestHttp.Sse(payload)));
        using var http = new HttpClient(handler);
        await using var bridge = new OpenRouterLlmBridge(http);
        bridge.Configure("sk-or-key", "test-model", ReasoningEffortLevel.Auto);
        await bridge.StartAsync();

        AnswerStreamUpdate? final = null;
        bridge.AnswerUpdated += u =>
        {
            if (u.IsFinal)
            {
                final = u;
            }
        };

        var sw = Stopwatch.StartNew();
        await bridge.SendAskAsync("q", isNewSession: true);
        sw.Stop();

        _output.WriteLine($"OpenRouter bridge {chunks} SSE chunks: {sw.ElapsedMilliseconds} ms");
        Assert.NotNull(final);
        Assert.Equal(chunks * "token-".Length, final!.FullText.Length);
        Assert.True(sw.ElapsedMilliseconds < 5_000, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void TranscriptBuffer_200kAddsWithSmallCap_UnderBudget()
    {
        var buffer = new TranscriptBuffer(maxEntries: 300, maxAge: TimeSpan.FromHours(1));
        var now = DateTimeOffset.UtcNow;

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 200_000; i++)
        {
            buffer.Add(i % 2 == 0 ? SpeakerChannel.Teacher : SpeakerChannel.User, "entry", now);
        }

        sw.Stop();
        _output.WriteLine($"TranscriptBuffer 200k adds (cap 300): {sw.ElapsedMilliseconds} ms");
        Assert.Equal(300, buffer.GetRecent(1_000).Count);
        Assert.True(sw.ElapsedMilliseconds < 3_000, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Catalog_Parses5000Models_UnderBudget()
    {
        var models = new StringBuilder("{\"data\":[");
        for (int i = 0; i < 5_000; i++)
        {
            if (i > 0)
            {
                models.Append(',');
            }

            models.Append(
                $"{{\"id\":\"vendor/model-{i}:free\",\"name\":\"Model {i}\",\"context_length\":131072," +
                "\"pricing\":{\"prompt\":\"0\",\"completion\":\"0\"},\"supported_parameters\":[\"reasoning\"]," +
                "\"architecture\":{\"input_modalities\":[\"text\"],\"output_modalities\":[\"text\"]}}");
        }

        models.Append("]}");
        string json = models.ToString();

        var handler = new StubHttpMessageHandler((req, _) => Task.FromResult(
            req.RequestUri!.ToString().Contains("output_modalities=transcription")
                ? TestHttp.Json("""{"data":[]}""")
                : TestHttp.Json(json)));

        using var http = new HttpClient(handler);
        using var catalog = new OpenRouterModelCatalogService(http);

        var sw = Stopwatch.StartNew();
        var snapshot = await catalog.GetCatalogAsync(forceRefresh: true);
        sw.Stop();

        _output.WriteLine($"Catalog parse 5000 models: {sw.ElapsedMilliseconds} ms");
        Assert.Equal(5_001, snapshot.LlmModels.Count); // 5000 + openrouter/free default
        Assert.True(sw.ElapsedMilliseconds < 3_000, $"took {sw.ElapsedMilliseconds} ms");
    }
}
