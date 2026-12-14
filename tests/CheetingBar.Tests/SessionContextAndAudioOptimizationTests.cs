using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using CheetingBar.Core.Audio;
using CheetingBar.Core.Bridge;
using CheetingBar.Core.Interfaces;
using CheetingBar.Core.Models;
using CheetingBar.Core.Orchestration;
using CheetingBar.Core.Transcript;

namespace CheetingBar.Tests;

public sealed class SessionContextAndAudioOptimizationTests
{
    // ---------------------------------------------------------------------
    // 1. Smart Context: PromptBuilder & LLM Bridges
    // ---------------------------------------------------------------------

    [Fact]
    public void PromptBuilder_BuildSystemPrompt_IncludesRoleAndPopulatedPrepSectionsOnly()
    {
        var builder = new PromptBuilder();

        var full = builder.BuildSystemPrompt(
            sessionContext: "  Операційні системи  ",
            expectedQuestions: "Планувальники, deadlock",
            teacherPreferences: "Коротко і з прикладом");

        Assert.Contains("асистент-суфлер", full);
        Assert.Contains("Контекст предмету / теми: Операційні системи", full);
        Assert.Contains("Про що можуть питати та корисні факти:\nПланувальники, deadlock", full);
        Assert.Contains("Як викладач хоче чути відповідь", full);
        Assert.Contains("Коротко і з прикладом", full);

        var minimal = builder.BuildSystemPrompt(sessionContext: "   ", expectedQuestions: null, teacherPreferences: "");
        Assert.Contains("асистент-суфлер", minimal);
        Assert.DoesNotContain("Контекст предмету / теми:", minimal);
        Assert.DoesNotContain("Про що можуть питати", minimal);
        Assert.DoesNotContain("Як викладач хоче чути", minimal);
    }

    [Fact]
    public void PromptBuilder_BuildTurnPrompt_SeparatesSystemPrompt_StripsModeFromHistory_AndDeduplicatesConsecutive()
    {
        var builder = new PromptBuilder();
        var now = DateTimeOffset.UtcNow;
        var entries = new[]
        {
            new TranscriptEntry(1, now, SpeakerChannel.Teacher, "Що таке індекс у SQL?"),
            new TranscriptEntry(2, now.AddSeconds(1), SpeakerChannel.Teacher, "  що таке індекс у sql?  "), // consecutive duplicate -> drop
            new TranscriptEntry(3, now.AddSeconds(2), SpeakerChannel.User, "Що таке індекс у SQL?"),       // different speaker -> keep
            new TranscriptEntry(4, now.AddSeconds(3), SpeakerChannel.Teacher, "Що таке індекс у SQL?")     // non-consecutive -> keep
        };

        var turn = builder.BuildTurnPrompt(
            entries,
            AnswerMode.Detailed,
            sessionContext: "Бази даних",
            expectedQuestions: "B-Tree, Hash index",
            teacherPreferences: "Чіткі терміни");

        Assert.False(turn.IsReask);
        Assert.Contains("асистент-суфлер", turn.SystemPrompt);
        Assert.Contains("Бази даних", turn.SystemPrompt);
        Assert.Contains("B-Tree, Hash index", turn.SystemPrompt);
        Assert.Contains("Чіткі терміни", turn.SystemPrompt);

        // UserPrompt has mode directive, does NOT repeat system role/context
        Assert.Contains("Формат «Детально»", turn.UserPrompt);
        Assert.DoesNotContain("асистент-суфлер", turn.UserPrompt);
        Assert.DoesNotContain("Бази даних", turn.UserPrompt);

        // HistoryUserPrompt is clean dialogue without mode directive or section header
        Assert.DoesNotContain("Формат «Детально»", turn.HistoryUserPrompt);
        Assert.DoesNotContain("Нові репліки з останнього запиту:", turn.HistoryUserPrompt);
        var historyLines = turn.HistoryUserPrompt.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, historyLines.Length);
        Assert.Equal("[Викладач]: Що таке індекс у SQL?", historyLines[0]);
        Assert.Equal("[Я]: Що таке індекс у SQL?", historyLines[1]);
        Assert.Equal("[Викладач]: Що таке індекс у SQL?", historyLines[2]);

        // Re-ask turn keeps HistoryUserPrompt compact without duplicating fallback dialogue
        var reask = builder.BuildTurnPrompt(
            Array.Empty<TranscriptEntry>(),
            AnswerMode.Code,
            sessionContext: "Бази даних",
            fallbackRecentEntries: new[] { entries[0] });

        Assert.True(reask.IsReask);
        Assert.Contains("Формат «Код»", reask.UserPrompt);
        Assert.Contains("[Викладач]: Що таке індекс у SQL?", reask.UserPrompt);
        Assert.DoesNotContain("Формат «Код»", reask.HistoryUserPrompt);
        Assert.DoesNotContain("[Викладач]: Що таке індекс у SQL?", reask.HistoryUserPrompt);
        Assert.Contains("переформулюй", reask.HistoryUserPrompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GroqLlmBridge_SendsSystemRoleFirst_CapsHistoryTo4Pairs_AndStoresCleanHistoryPrompt()
    {
        var capturedRequests = new List<(string Role, string Content)[]>();
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            string body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var msgs = doc.RootElement.GetProperty("messages").EnumerateArray()
                .Select(m => (
                    m.GetProperty("role").GetString() ?? string.Empty,
                    m.GetProperty("content").GetString() ?? string.Empty))
                .ToArray();
            capturedRequests.Add(msgs);

            int turnIndex = capturedRequests.Count;
            return TestHttp.Sse($"data: {{\"choices\":[{{\"delta\":{{\"content\":\"ans-{turnIndex}\"}}}}]}}\n\ndata: [DONE]\n\n");
        });

        using var http = new HttpClient(handler);
        await using var bridge = new GroqLlmBridge(http);
        bridge.Configure("gsk_test", "llama-3.3-70b-versatile", ReasoningEffortLevel.None);
        await bridge.StartAsync();

        const string systemPrompt = "SYSTEM-ROLE-AND-PREP";
        for (int i = 1; i <= 6; i++)
        {
            await bridge.SendAskAsync(
                prompt: $"MODE-DIRECTIVE-{i}\n[Викладач]: q-{i}",
                isNewSession: i == 1,
                image: null,
                systemPrompt: systemPrompt,
                historyPrompt: $"[Викладач]: q-{i}");
        }

        Assert.Equal(6, capturedRequests.Count);

        // Every request sends system message first and never exceeds 10 messages (1 system + 8 history + 1 current)
        foreach (var msgs in capturedRequests)
        {
            Assert.Equal("system", msgs[0].Role);
            Assert.Equal(systemPrompt, msgs[0].Content);
            Assert.InRange(msgs.Length, 2, 10);
            Assert.Equal(1, msgs.Count(m => m.Role == "system"));
        }

        // Turn 6 sees system + turns 2..5 (4 Q&A pairs = 8 history msgs) + turn 6 current prompt = 10 total
        var last = capturedRequests[^1];
        Assert.Equal(10, last.Length);
        Assert.Equal(("user", "[Викладач]: q-2"), last[1]);
        Assert.Equal(("assistant", "ans-2"), last[2]);
        Assert.Equal(("user", "[Викладач]: q-5"), last[7]);
        Assert.Equal(("assistant", "ans-5"), last[8]);
        Assert.Equal(("user", "MODE-DIRECTIVE-6\n[Викладач]: q-6"), last[9]);

        // Stored history messages must NOT contain transient mode directives
        for (int idx = 1; idx <= 8; idx++)
        {
            Assert.DoesNotContain("MODE-DIRECTIVE-", last[idx].Content);
        }
    }

    [Fact]
    public async Task OpenRouterLlmBridge_SendsSystemRoleFirst_CapsHistoryTo4Pairs_AndStoresCleanHistoryPrompt()
    {
        var capturedRequests = new List<(string Role, string Content)[]>();
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            string body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var msgs = doc.RootElement.GetProperty("messages").EnumerateArray()
                .Select(m => (
                    m.GetProperty("role").GetString() ?? string.Empty,
                    m.GetProperty("content").GetString() ?? string.Empty))
                .ToArray();
            capturedRequests.Add(msgs);

            int turnIndex = capturedRequests.Count;
            return TestHttp.Sse($"data: {{\"choices\":[{{\"delta\":{{\"content\":\"or-ans-{turnIndex}\"}}}}]}}\n\ndata: [DONE]\n\n");
        });

        using var http = new HttpClient(handler);
        await using var bridge = new OpenRouterLlmBridge(http);
        bridge.Configure("sk-or-test", "meta-llama/llama-3.3-70b-instruct:free", ReasoningEffortLevel.Auto);
        await bridge.StartAsync();

        const string systemPrompt = "OR-SYSTEM-ROLE-AND-PREP";
        for (int i = 1; i <= 6; i++)
        {
            await bridge.SendAskAsync(
                prompt: $"MODE-DIRECTIVE-{i}\n[Викладач]: q-{i}",
                isNewSession: i == 1,
                image: null,
                systemPrompt: systemPrompt,
                historyPrompt: $"[Викладач]: q-{i}");
        }

        Assert.Equal(6, capturedRequests.Count);
        foreach (var msgs in capturedRequests)
        {
            Assert.Equal("system", msgs[0].Role);
            Assert.Equal(systemPrompt, msgs[0].Content);
            Assert.InRange(msgs.Length, 2, 10);
            Assert.Equal(1, msgs.Count(m => m.Role == "system"));
        }

        var last = capturedRequests[^1];
        Assert.Equal(10, last.Length);
        Assert.Equal(("user", "[Викладач]: q-2"), last[1]);
        Assert.Equal(("assistant", "or-ans-2"), last[2]);
        Assert.Equal(("user", "[Викладач]: q-5"), last[7]);
        Assert.Equal(("assistant", "or-ans-5"), last[8]);
        Assert.Equal(("user", "MODE-DIRECTIVE-6\n[Викладач]: q-6"), last[9]);

        for (int idx = 1; idx <= 8; idx++)
        {
            Assert.DoesNotContain("MODE-DIRECTIVE-", last[idx].Content);
        }
    }

    // ---------------------------------------------------------------------
    // 2. Audio Coalescing: SttSegmentBatchQueue & DualAudioCaptureService
    // ---------------------------------------------------------------------

    [Fact]
    public void SttSegmentBatchQueue_TryPeekHead_TracksMergedSamplesAndPreservesFirstTimestamp()
    {
        var queue = new SttSegmentBatchQueue(silenceGapSamples: 2_400, maxBatchedSamples: 448_000);

        Assert.False(queue.TryPeekHead(out _, out _, out _));

        queue.Enqueue(SpeakerChannel.Teacher, new float[16_000], enqueuedAtTicks: 10_000);
        Assert.True(queue.TryPeekHead(out var ch1, out int samples1, out long ticks1));
        Assert.Equal(SpeakerChannel.Teacher, ch1);
        Assert.Equal(16_000, samples1);
        Assert.Equal(10_000, ticks1);

        // Coalesced same-channel segment updates totalSamples while preserving firstEnqueuedTicks
        queue.Enqueue(SpeakerChannel.Teacher, new float[24_000], enqueuedAtTicks: 12_500);
        Assert.Equal(1, queue.PendingBatchCount);
        Assert.True(queue.TryPeekHead(out var ch2, out int samples2, out long ticks2));
        Assert.Equal(SpeakerChannel.Teacher, ch2);
        Assert.Equal(16_000 + 2_400 + 24_000, samples2);
        Assert.Equal(10_000, ticks2);

        // Different channel starts a new batch without altering head metadata
        queue.Enqueue(SpeakerChannel.User, new float[8_000], enqueuedAtTicks: 13_000);
        Assert.Equal(2, queue.PendingBatchCount);
        Assert.True(queue.TryPeekHead(out var ch3, out int samples3, out long ticks3));
        Assert.Equal(SpeakerChannel.Teacher, ch3);
        Assert.Equal(16_000 + 2_400 + 24_000, samples3);
        Assert.Equal(10_000, ticks3);
    }

    [Fact]
    public async Task DualAudioCaptureService_AdaptiveCoalescing_MergesShortSegmentsIntoSingleSttCall()
    {
        var sttCallReceived = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sttClient = new FakeCloudSttClient((wav, _, _) =>
        {
            sttCallReceived.TrySetResult(wav);
            return Task.FromResult("Поясни різницю між TCP і UDP.");
        });

        await using var service = new DualAudioCaptureService(groqClient: sttClient);
        service.MinRequestIntervalOverride = TimeSpan.Zero;
        service.AdaptiveCoalesceTargetSamples = 160_000; // 10 s
        service.AdaptiveCoalesceMaxWait = TimeSpan.FromMilliseconds(220);

        var transcribed = new List<(SpeakerChannel Channel, string Text)>();
        var utteranceReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.UtteranceTranscribed += (ch, text) =>
        {
            transcribed.Add((ch, text));
            utteranceReceived.TrySetResult();
        };

        await service.StartAsync(CreateOfflineAudioSettings());

        // Enqueue two short 2-second speech segments (32,000 samples each) within the hold window
        service.EnqueueSegmentForTesting(SpeakerChannel.Teacher, CreateSpeechTone(32_000));
        await Task.Delay(50);
        service.EnqueueSegmentForTesting(SpeakerChannel.Teacher, CreateSpeechTone(32_000));

        byte[] wav = await sttCallReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await utteranceReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Give worker a moment to confirm no second STT call fires
        await Task.Delay(120);

        Assert.Equal(1, sttClient.CallCount);
        // Combined PCM16 WAV = 44-byte header + (32000 + 2400 + 32000) * 2 bytes = 132,844 bytes
        Assert.Equal(44 + (32_000 + SttSegmentBatchQueue.DefaultSilenceGapSamples + 32_000) * 2, wav.Length);
        Assert.Single(transcribed);
        Assert.Equal(SpeakerChannel.Teacher, transcribed[0].Channel);
    }

    [Fact]
    public async Task DualAudioCaptureService_FlushPendingSpeechAsync_FlushesImmediatelyWithoutWaitingForCoalesceWindow()
    {
        var sttClient = new FakeCloudSttClient((_, _, _) => Task.FromResult("Термінове питання викладача"));

        await using var service = new DualAudioCaptureService(groqClient: sttClient);
        // Very long hold/pace windows prove FlushPendingSpeechAsync bypasses both immediately
        service.AdaptiveCoalesceTargetSamples = 160_000;
        service.AdaptiveCoalesceMaxWait = TimeSpan.FromSeconds(30);
        service.MinRequestIntervalOverride = TimeSpan.FromSeconds(30);

        var transcribed = new List<string>();
        service.UtteranceTranscribed += (_, text) => transcribed.Add(text);

        await service.StartAsync(CreateOfflineAudioSettings());

        service.EnqueueSegmentForTesting(SpeakerChannel.Teacher, CreateSpeechTone(24_000));

        var sw = Stopwatch.StartNew();
        await service.FlushPendingSpeechAsync().WaitAsync(TimeSpan.FromSeconds(3));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected immediate flush, took {sw.Elapsed.TotalMilliseconds:F0} ms");
        Assert.Equal(1, sttClient.CallCount);
        Assert.Single(transcribed);
        Assert.Equal("Термінове питання викладача", transcribed[0]);
    }

    // ---------------------------------------------------------------------
    // 3. Parallel Screenshot + STT Flush
    // ---------------------------------------------------------------------

    [Fact]
    public async Task AssistantOrchestrator_AskNowAsync_RunsFlushAndScreenCaptureConcurrently()
    {
        var flushEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var captureEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var audio = new ControlledAudioPipeline
        {
            OnFlushAsync = async ct =>
            {
                flushEntered.TrySetResult();
                // Proves concurrency: would deadlock if CaptureActiveScreenAsync only started after flush finished
                await captureEntered.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
            }
        };

        var sampleImage = new CapturedScreenImage(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, 1280, 720);
        var capture = new ControlledScreenCaptureService(async ct =>
        {
            captureEntered.TrySetResult();
            // Proves concurrency: would deadlock if FlushPendingSpeechAsync only started after capture finished
            await flushEntered.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
            return sampleImage;
        });

        var groq = new RecordingLlmBridge();
        var openRouter = new RecordingLlmBridge();
        var settingsStore = new InMemorySettingsStore(new AppSettings
        {
            Provider = LlmProvider.Groq,
            GroqApiKey = "gsk_test",
            GroqLlmModel = "meta-llama/llama-4-scout-17b-16e-instruct",
            DefaultAnswerMode = AnswerMode.Code,
            CaptureScreenInCodeMode = true
        });

        await using var orchestrator = new AssistantOrchestrator(
            audio, groq, openRouter, settingsStore, new StubCatalogService(), capture);
        await orchestrator.StartAsync();

        audio.Emit(SpeakerChannel.Teacher, "Поясни цей алгоритм");
        await orchestrator.AskNowAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(flushEntered.Task.IsCompletedSuccessfully);
        Assert.True(captureEntered.Task.IsCompletedSuccessfully);
        Assert.Single(groq.SentAsks);
        Assert.Same(sampleImage, groq.SentAsks[0].Image);
        Assert.Contains("Поясни цей алгоритм", groq.SentAsks[0].Prompt);
    }

    // ---------------------------------------------------------------------
    // 4. SSE Stall Watchdog (Groq & OpenRouter)
    // ---------------------------------------------------------------------

    [Fact]
    public async Task GroqLlmBridge_StreamWatchdog_TimesOutCleanlyWhenNoTokensArrive_AndResetsBusy()
    {
        int call = 0;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            if (Interlocked.Increment(ref call) == 1)
            {
                return Task.FromResult(CreateStreamingResponse(new HangingStream()));
            }

            return Task.FromResult(TestHttp.Sse("data: {\"choices\":[{\"delta\":{\"content\":\"Відновилось\"}}]}\n\ndata: [DONE]\n\n"));
        });

        using var http = new HttpClient(handler);
        await using var bridge = new GroqLlmBridge(http);
        bridge.StreamFirstTokenTimeout = TimeSpan.FromMilliseconds(120);
        bridge.StreamChunkIdleTimeout = TimeSpan.FromMilliseconds(120);
        bridge.Configure("gsk_test", "llama-3.3-70b-versatile", ReasoningEffortLevel.None);
        await bridge.StartAsync();

        await Assert.ThrowsAsync<TimeoutException>(() => bridge.SendAskAsync("q1", isNewSession: true));
        Assert.False(bridge.CurrentStatus.Busy);

        // Subsequent request works cleanly
        var reqId = await bridge.SendAskAsync("q2", isNewSession: true);
        Assert.False(string.IsNullOrWhiteSpace(reqId));
        Assert.False(bridge.CurrentStatus.Busy);
    }

    [Fact]
    public async Task GroqLlmBridge_StreamWatchdog_PreservesPartialTextAndEmitsStreamTimeout()
    {
        const string firstChunk = "data: {\"choices\":[{\"delta\":{\"content\":\"Часткова відповідь\"}}]}\n\n";
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(CreateStreamingResponse(new PartialThenHangStream(firstChunk))));

        using var http = new HttpClient(handler);
        await using var bridge = new GroqLlmBridge(http);
        bridge.StreamFirstTokenTimeout = TimeSpan.FromSeconds(5);
        bridge.StreamChunkIdleTimeout = TimeSpan.FromMilliseconds(120);
        bridge.Configure("gsk_test", "llama-3.3-70b-versatile", ReasoningEffortLevel.None);
        await bridge.StartAsync();

        var errorCodes = new List<string>();
        AnswerStreamUpdate? finalUpdate = null;
        bridge.ErrorReceived += (_, code, _) => errorCodes.Add(code);
        bridge.AnswerUpdated += u =>
        {
            if (u.IsFinal)
            {
                finalUpdate = u;
            }
        };

        await bridge.SendAskAsync("q1", isNewSession: true);

        Assert.False(bridge.CurrentStatus.Busy);
        Assert.Contains("STREAM_TIMEOUT", errorCodes);
        Assert.NotNull(finalUpdate);
        Assert.Equal("Часткова відповідь", finalUpdate!.FullText);
    }

    [Fact]
    public async Task OpenRouterLlmBridge_StreamWatchdog_TimesOutCleanlyWhenNoTokensArrive_AndResetsBusy()
    {
        int call = 0;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            if (Interlocked.Increment(ref call) == 1)
            {
                return Task.FromResult(CreateStreamingResponse(new HangingStream()));
            }

            return Task.FromResult(TestHttp.Sse("data: {\"choices\":[{\"delta\":{\"content\":\"OK\"}}]}\n\ndata: [DONE]\n\n"));
        });

        using var http = new HttpClient(handler);
        await using var bridge = new OpenRouterLlmBridge(http);
        bridge.StreamFirstTokenTimeout = TimeSpan.FromMilliseconds(120);
        bridge.StreamChunkIdleTimeout = TimeSpan.FromMilliseconds(120);
        bridge.Configure("sk-or-test", "meta-llama/llama-3.3-70b-instruct:free", ReasoningEffortLevel.Auto);
        await bridge.StartAsync();

        await Assert.ThrowsAsync<TimeoutException>(() => bridge.SendAskAsync("q1", isNewSession: true));
        Assert.False(bridge.CurrentStatus.Busy);

        var reqId = await bridge.SendAskAsync("q2", isNewSession: true);
        Assert.False(string.IsNullOrWhiteSpace(reqId));
        Assert.False(bridge.CurrentStatus.Busy);
    }

    [Fact]
    public async Task OpenRouterLlmBridge_StreamWatchdog_PreservesPartialTextAndEmitsStreamTimeout()
    {
        const string firstChunk = "data: {\"choices\":[{\"delta\":{\"content\":\"Часткова OpenRouter\"}}]}\n\n";
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(CreateStreamingResponse(new PartialThenHangStream(firstChunk))));

        using var http = new HttpClient(handler);
        await using var bridge = new OpenRouterLlmBridge(http);
        bridge.StreamFirstTokenTimeout = TimeSpan.FromSeconds(5);
        bridge.StreamChunkIdleTimeout = TimeSpan.FromMilliseconds(120);
        bridge.Configure("sk-or-test", "meta-llama/llama-3.3-70b-instruct:free", ReasoningEffortLevel.Auto);
        await bridge.StartAsync();

        var errorCodes = new List<string>();
        AnswerStreamUpdate? finalUpdate = null;
        bridge.ErrorReceived += (_, code, _) => errorCodes.Add(code);
        bridge.AnswerUpdated += u =>
        {
            if (u.IsFinal)
            {
                finalUpdate = u;
            }
        };

        await bridge.SendAskAsync("q1", isNewSession: true);

        Assert.False(bridge.CurrentStatus.Busy);
        Assert.Contains("STREAM_TIMEOUT", errorCodes);
        Assert.NotNull(finalUpdate);
        Assert.Equal("Часткова OpenRouter", finalUpdate!.FullText);
    }

    // ---------------------------------------------------------------------
    // 5. Full Session Isolation
    // ---------------------------------------------------------------------

    [Fact]
    public async Task AssistantOrchestrator_StartNewChatAsync_ClearsBothBridges_ResetsAudio_AndCancelsInFlightAsk()
    {
        var askEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var askCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var groq = new RecordingLlmBridge
        {
            OnAskAsync = async ct =>
            {
                askEntered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException)
                {
                    askCancelled.TrySetResult();
                    throw;
                }
            }
        };
        var openRouter = new RecordingLlmBridge();
        var audio = new ControlledAudioPipeline();
        var settingsStore = new InMemorySettingsStore(new AppSettings
        {
            Provider = LlmProvider.Groq,
            GroqApiKey = "gsk_test",
            OpenRouterApiKey = "sk-or-test"
        });

        await using var orchestrator = new AssistantOrchestrator(
            audio, groq, openRouter, settingsStore, new StubCatalogService());

        var answerUpdates = new List<AnswerStreamUpdate>();
        orchestrator.AnswerUpdated += answerUpdates.Add;

        await orchestrator.StartAsync();

        audio.Emit(SpeakerChannel.Teacher, "Старе питання з попередньої сесії");
        var inFlightAsk = orchestrator.AskNowAsync();
        await askEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Trigger StartNewChatAsync while AskNowAsync is in flight
        await orchestrator.StartNewChatAsync();

        await askCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await inFlightAsk.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, audio.ResetSessionCount);
        Assert.Equal(1, groq.NewChatCalls);
        Assert.Equal(1, openRouter.NewChatCalls);
        Assert.False(orchestrator.IsStreaming);
        Assert.Contains(answerUpdates, u => u.FullText == string.Empty && u.IsFinal);
    }

    [Fact]
    public async Task DualAudioCaptureService_ResetSession_CancelsAndDiscardsInFlightSttFromPreviousSession()
    {
        var firstCallStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirstCallToReturn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool firstCallTokenWasCancelled = false;
        int callNumber = 0;

        var sttClient = new FakeCloudSttClient(async (_, _, ct) =>
        {
            int n = Interlocked.Increment(ref callNumber);
            if (n == 1)
            {
                firstCallStarted.TrySetResult();
                // Even if an STT client ignores cancellation and returns a stale result after ResetSession,
                // DualAudioCaptureService must discard it because batchSessionId != _sessionId.
                await allowFirstCallToReturn.Task.WaitAsync(TimeSpan.FromSeconds(5));
                firstCallTokenWasCancelled = ct.IsCancellationRequested;
                return "Стара фраза з попередньої сесії";
            }

            return "Свіжа фраза нової сесії";
        });

        await using var service = new DualAudioCaptureService(groqClient: sttClient);
        service.MinRequestIntervalOverride = TimeSpan.Zero;
        service.AdaptiveCoalesceTargetSamples = 1; // transmit immediately
        service.AdaptiveCoalesceMaxWait = TimeSpan.Zero;

        var emitted = new List<string>();
        var secondEmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.UtteranceTranscribed += (_, text) =>
        {
            emitted.Add(text);
            if (text == "Свіжа фраза нової сесії")
            {
                secondEmitted.TrySetResult();
            }
        };

        await service.StartAsync(CreateOfflineAudioSettings());

        // Session 0 segment starts transcribing
        service.EnqueueSegmentForTesting(SpeakerChannel.Teacher, CreateSpeechTone(24_000));
        await firstCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Reset session while session 0 STT call is in-flight
        service.ResetSession();
        allowFirstCallToReturn.TrySetResult();

        // Enqueue session 1 segment and verify only session 1's transcript is emitted
        service.EnqueueSegmentForTesting(SpeakerChannel.Teacher, CreateSpeechTone(24_000));
        await secondEmitted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(firstCallTokenWasCancelled);
        Assert.Single(emitted);
        Assert.Equal("Свіжа фраза нової сесії", emitted[0]);
    }

    // ---------------------------------------------------------------------
    // Test Helpers & Doubles
    // ---------------------------------------------------------------------

    private static AppSettings CreateOfflineAudioSettings() => new()
    {
        SttProvider = SttProvider.Groq,
        GroqApiKey = "gsk_test",
        CaptureSystemAudio = false,
        CaptureMicrophone = false
    };

    private static float[] CreateSpeechTone(int sampleCount)
    {
        var samples = new float[sampleCount];
        for (int i = 0; i < sampleCount; i++)
        {
            samples[i] = 0.2f * MathF.Sin(2f * MathF.PI * 440f * i / 16_000f);
        }

        return samples;
    }

    private static HttpResponseMessage CreateStreamingResponse(Stream stream)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(stream)
        };
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
        return response;
    }

    private sealed class HangingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private sealed class PartialThenHangStream : Stream
    {
        private readonly byte[] _initialBytes;
        private int _offset;

        public PartialThenHangStream(string initialText)
        {
            _initialBytes = Encoding.UTF8.GetBytes(initialText);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < _initialBytes.Length)
            {
                int toCopy = Math.Min(buffer.Length, _initialBytes.Length - _offset);
                _initialBytes.AsSpan(_offset, toCopy).CopyTo(buffer.Span);
                _offset += toCopy;
                return toCopy;
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private sealed class FakeCloudSttClient(Func<byte[], AppSettings, CancellationToken, Task<string>> handler) : ICloudSttClient
    {
        private int _callCount;
        public SttProvider Provider => SttProvider.Groq;
        public int CallCount => Volatile.Read(ref _callCount);

        public Task<string> TranscribeWavAsync(byte[] wavBytes, AppSettings settings, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _callCount);
            return handler(wavBytes, settings, ct);
        }
    }

    private sealed class InMemorySettingsStore(AppSettings initial) : ISettingsStore
    {
        private AppSettings _settings = initial.Clone();
        public string SettingsFilePath => "memory://settings.json";
        public AppSettings Load() => _settings.Clone();
        public void Save(AppSettings settings) => _settings = settings.Clone();
    }

    private sealed class ControlledAudioPipeline : ISpeechTranscriptionPipeline
    {
        public bool IsRunning => true;
        public bool IsPaused => false;
        public string ActiveBackend => "Fake";
        public string? LastError => null;
        public int ResetSessionCount { get; private set; }
        public Func<CancellationToken, Task>? OnFlushAsync { get; set; }

        public event Action<SpeakerChannel, string>? UtteranceTranscribed;
        public event Action<string>? StatusChanged { add { } remove { } }
        public event Action<string>? ErrorOccurred { add { } remove { } }

        public void Emit(SpeakerChannel channel, string text) => UtteranceTranscribed?.Invoke(channel, text);
        public IReadOnlyList<AudioDeviceInfo> GetOutputDevices() => Array.Empty<AudioDeviceInfo>();
        public IReadOnlyList<AudioDeviceInfo> GetInputDevices() => Array.Empty<AudioDeviceInfo>();
        public Task StartAsync(AppSettings settings, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public void SetPaused(bool paused) { }
        public void ResetSession() => ResetSessionCount++;
        public Task FlushPendingSpeechAsync(CancellationToken ct = default) => OnFlushAsync?.Invoke(ct) ?? Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ControlledScreenCaptureService(Func<CancellationToken, Task<CapturedScreenImage?>> handler) : IScreenCaptureService
    {
        public Task<CapturedScreenImage?> CaptureActiveScreenAsync(CancellationToken ct = default) => handler(ct);
    }

    private sealed class RecordingLlmBridge : IGroqLlmBridge, IOpenRouterBridge
    {
        public int NewChatCalls { get; private set; }
        public Func<CancellationToken, Task>? OnAskAsync { get; set; }
        public List<(string Prompt, string? SystemPrompt, string? HistoryPrompt, bool IsNewSession, CapturedScreenImage? Image)> SentAsks { get; } = new();

        public BridgeStatus CurrentStatus => BridgeStatus.Initial;
        public event Action<BridgeStatus>? StatusChanged { add { } remove { } }
        public event Action<AnswerStreamUpdate>? AnswerUpdated { add { } remove { } }
        public event Action<string, string, string>? ErrorReceived { add { } remove { } }

        public void Configure(string apiKey, string model, ReasoningEffortLevel reasoningEffort) { }
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        public Task<string> SendAskAsync(string prompt, bool isNewSession, CancellationToken ct = default) =>
            SendAskAsync(prompt, isNewSession, null, null, null, ct);

        public Task<string> SendAskAsync(string prompt, bool isNewSession, CapturedScreenImage? image, CancellationToken ct = default) =>
            SendAskAsync(prompt, isNewSession, image, null, null, ct);

        public async Task<string> SendAskAsync(
            string prompt,
            bool isNewSession,
            CapturedScreenImage? image,
            string? systemPrompt,
            string? historyPrompt,
            CancellationToken ct = default)
        {
            SentAsks.Add((prompt, systemPrompt, historyPrompt, isNewSession, image));
            if (OnAskAsync is not null)
            {
                await OnAskAsync(ct);
            }

            return "req-ok";
        }

        public Task<bool> SendNewChatAsync(CancellationToken ct = default)
        {
            NewChatCalls++;
            return Task.FromResult(true);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubCatalogService : IOpenRouterModelCatalogService
    {
        public Task<OpenRouterCatalogSnapshot> GetCatalogAsync(string? apiKey = null, bool forceRefresh = false, CancellationToken ct = default) =>
            Task.FromResult(new OpenRouterCatalogSnapshot(Array.Empty<OpenRouterModelInfo>(), Array.Empty<OpenRouterModelInfo>(), DateTimeOffset.UtcNow));
        public Task<IReadOnlyList<GroqModelInfo>> GetGroqChatModelsAsync(string? apiKey = null, bool forceRefresh = false, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GroqModelInfo>>(Array.Empty<GroqModelInfo>());
        public Task<ApiConnectionCheckResult> TestOpenRouterKeyAsync(string apiKey, CancellationToken ct = default) =>
            Task.FromResult(new ApiConnectionCheckResult(true, "ok"));
        public Task<ApiConnectionCheckResult> TestGroqKeyAsync(string apiKey, CancellationToken ct = default) =>
            Task.FromResult(new ApiConnectionCheckResult(true, "ok"));
    }
}
