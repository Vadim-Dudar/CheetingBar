using System.Text;
using CheetingBar.Core.Audio;
using CheetingBar.Core.Bridge;
using CheetingBar.Core.Config;
using CheetingBar.Core.Models;
using CheetingBar.Core.Stt;
using NAudio.Wave;

namespace CheetingBar.Tests;

/// <summary>
/// Regression tests for defects found during adversarial testing.
/// Run just these with:
///   dotnet test --filter "Category=KnownBug"
/// </summary>
[Trait("Category", "KnownBug")]
public sealed class KnownBugsTests
{
    // BUG 2: OpenRouterLlmBridge (and GroqLlmBridge) parse every "data:" line through
    // TryParseSseChunk, which catches JsonException only. A syntactically valid but
    // non-object JSON payload throws InvalidOperationException out of SendAskAsync.
    [Theory]
    [InlineData("[]")]
    [InlineData("123")]
    [InlineData("\"text\"")]
    [InlineData("null")]
    public async Task OpenRouterBridge_IgnoresNonObjectSseJson__BUG(string badPayload)
    {
        string sse = "data: " + badPayload + "\n" +
                     "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\n" +
                     "data: [DONE]\n";

        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(TestHttp.Sse(sse)));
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

        await bridge.SendAskAsync("q", isNewSession: true);

        Assert.NotNull(final);
        Assert.Equal("ok", final!.FullText);
    }

    [Fact]
    public async Task GroqBridge_IgnoresNonObjectSseJson__BUG()
    {
        string sse = "data: []\n" +
                     "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\n" +
                     "data: [DONE]\n";

        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(TestHttp.Sse(sse)));
        using var http = new HttpClient(handler);
        await using var bridge = new GroqLlmBridge(http);
        bridge.Configure("gsk_key", "llama-3.3-70b-versatile", ReasoningEffortLevel.None);
        await bridge.StartAsync();

        AnswerStreamUpdate? final = null;
        bridge.AnswerUpdated += u =>
        {
            if (u.IsFinal)
            {
                final = u;
            }
        };

        await bridge.SendAskAsync("q", isNewSession: true);

        Assert.NotNull(final);
        Assert.Equal("ok", final!.FullText);
    }

    // BUG 3: GroqWhisperSttClient.ExtractTranscriptText falls back to the raw body when
    // the JSON object has no string "text" property, leaking JSON into the transcript.
    [Theory]
    [InlineData("{\"text\":null}")]
    [InlineData("{\"text\":123}")]
    [InlineData("{\"text\":{\"nested\":true}}")]
    public async Task GroqSttClient_NonStringTextField_IsNotLeakedAsTranscript__BUG(string body)
    {
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Json(body))));
        using var stt = new GroqWhisperSttClient(http);

        string text = await stt.TranscribeWavAsync(
            CheetingBar.Core.Audio.Pcm16WavEncoder.Encode(new float[100]),
            new AppSettings { GroqApiKey = "gsk_key" });

        Assert.Equal(string.Empty, text);
    }

    // BUG 4: SettingsStore.Load catches every deserialization error and returns
    // defaults for the WHOLE document, silently discarding valid saved settings
    // (including everything but the one bad field).
    [Fact]
    public void SettingsStore_OneInvalidFieldDoesNotWipeAllOtherSettings__BUG()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"cheetingbar-bug-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, """
                {
                  "provider": "NotARealProvider",
                  "sessionContext": "keep me",
                  "overlayOpacity": 0.5
                }
                """);

            var loaded = new SettingsStore(path).Load();

            Assert.Equal(LlmProvider.Groq, loaded.Provider);
            Assert.Equal("keep me", loaded.SessionContext);
            Assert.Equal(0.5, loaded.OverlayOpacity, precision: 6);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    // BUG 6: ThinkTagStreamFilter.ProcessDelta is O(n^2) for a single large chunk that
    // contains many think blocks: every block does _pending.ToString() plus a
    // StringBuilder.Remove(0, ...) shift over the whole remaining buffer.
    // Measured: 370 KB / 10k blocks => ~12 s on a modern x64 laptop.
    [Fact]
    public void ThinkTagStreamFilter_LargeChunkWithManyThinkBlocks_IsNotQuadratic__BUG()
    {
        const string openTag = "<" + "think>";
        const string closeTag = "</" + "think>";

        static string BuildChunk(int blocks, string open, string close)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < blocks; i++)
            {
                sb.Append("деякий текст ").Append(open).Append("приховане").Append(close);
            }

            return sb.ToString();
        }

        static double Measure(int blocks, string open, string close)
        {
            string payload = BuildChunk(blocks, open, close);
            double bestMs = double.MaxValue;
            for (int run = 0; run < 3; run++)
            {
                var filter = new ThinkTagStreamFilter();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                string visible = filter.ProcessDelta(payload);
                sw.Stop();
                Assert.Equal(blocks * "деякий текст ".Length, visible.Length);
                if (sw.Elapsed.TotalMilliseconds < bestMs)
                {
                    bestMs = sw.Elapsed.TotalMilliseconds;
                }
            }

            return bestMs;
        }

        _ = Measure(1_000, openTag, closeTag); // warm up JIT

        double small = Measure(1_000, openTag, closeTag);
        double large = Measure(5_000, openTag, closeTag);
        double ratio = large / Math.Max(0.25, small);

        // Linear work would scale ~5x; the quadratic implementation scales ~25x (seconds).
        Assert.True(
            ratio < 12 || large < 25.0,
            $"1000 blocks={small:0.00} ms, 5000 blocks={large:0.00} ms, ratio={ratio:0.0} (linear≈5, quadratic≈25)");
    }

    // BUG 7: AudioResampler.Process(ReadOnlySpan<byte>) drops trailing bytes that do not
    // form a complete sample frame. WASAPI callbacks are frame-aligned, but any caller
    // splitting a stream mid-frame permanently loses audio.
    [Fact]
    public void AudioResampler_MidFrameChunks_DoNotLoseSamples__BUG()
    {
        var format = new WaveFormat(16_000, 16, 1);
        byte[] all = new byte[10]; // 5 PCM16 samples

        float[] reference = AudioResampler.To16kMono(all, all.Length, format);
        Assert.Equal(5, reference.Length);

        var resampler = new AudioResampler();
        var streamed = new List<float>();
        streamed.AddRange(resampler.Process(all.AsSpan(0, 5), format));
        streamed.AddRange(resampler.Process(all.AsSpan(5, 5), format));

        Assert.Equal(reference, streamed);
    }
}
