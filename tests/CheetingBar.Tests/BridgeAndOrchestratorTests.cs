using System.Text.Json;
using CheetingBar.Core.Bridge;
using CheetingBar.Core.Config;
using CheetingBar.Core.Interfaces;
using CheetingBar.Core.Models;
using CheetingBar.Core.Orchestration;
using CheetingBar.Core.Transcript;

namespace CheetingBar.Tests;

public sealed class BridgeAndOrchestratorTests
{
    // ---------------------------------------------------------------------
    // 1. TranscriptBuffer Tests
    // ---------------------------------------------------------------------

    [Fact]
    public void TranscriptBuffer_EnforcesMaxEntries_AndIncrementalCursor_AndClear()
    {
        var buffer = new TranscriptBuffer(maxEntries: 3, maxAge: TimeSpan.FromMinutes(15));
        var t0 = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

        Assert.False(buffer.HasAnyEntries);
        Assert.False(buffer.HasUnsentEntries);

        var e1 = buffer.Add(SpeakerChannel.Teacher, "Питання 1", t0);
        var e2 = buffer.Add(SpeakerChannel.User, "Відповідь 1", t0.AddSeconds(5));
        var e3 = buffer.Add(SpeakerChannel.Teacher, "Питання 2", t0.AddSeconds(10));
        var e4 = buffer.Add(SpeakerChannel.Teacher, "Уточнення 2", t0.AddSeconds(15));

        Assert.True(buffer.HasAnyEntries);
        Assert.True(buffer.HasUnsentEntries);

        // Rolling cap = 3 -> e1 was dropped
        var pending = buffer.GetPendingSinceLastSend();
        Assert.Equal(3, pending.Count);
        Assert.Equal(new[] { e2.Id, e3.Id, e4.Id }, pending.Select(x => x.Id).ToArray());

        // Mark sent up to e3
        buffer.MarkSentUpTo(e3.Id);
        Assert.True(buffer.HasUnsentEntries);
        var remaining = buffer.GetPendingSinceLastSend();
        Assert.Single(remaining);
        Assert.Equal(e4.Id, remaining[0].Id);

        // Mark sent up to e4
        buffer.MarkSentUpTo(e4.Id);
        Assert.False(buffer.HasUnsentEntries);
        Assert.Empty(buffer.GetPendingSinceLastSend());

        // GetRecent returns chronological order
        var recent2 = buffer.GetRecent(2);
        Assert.Equal(2, recent2.Count);
        Assert.Equal("Питання 2", recent2[0].Text);
        Assert.Equal("Уточнення 2", recent2[1].Text);

        // Clear purges RAM and resets cursor
        buffer.Clear();
        Assert.False(buffer.HasAnyEntries);
        Assert.False(buffer.HasUnsentEntries);
        Assert.Empty(buffer.GetPendingSinceLastSend());
        Assert.Empty(buffer.GetRecent(5));

        var afterClear = buffer.Add(SpeakerChannel.Teacher, "Нова сесія", t0.AddMinutes(1));
        Assert.Equal(1, afterClear.Id);
        Assert.True(buffer.HasUnsentEntries);
        Assert.Single(buffer.GetPendingSinceLastSend());
    }

    [Fact]
    public void TranscriptBuffer_PrunesEntriesOlderThanMaxAge()
    {
        var buffer = new TranscriptBuffer(maxEntries: 50, maxAge: TimeSpan.FromMinutes(10));
        var t0 = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

        buffer.Add(SpeakerChannel.Teacher, "Стара фраза", t0);
        buffer.Add(SpeakerChannel.Teacher, "Свіжа фраза", t0.AddMinutes(11));

        var pending = buffer.GetPendingSinceLastSend();
        Assert.Single(pending);
        Assert.Equal("Свіжа фраза", pending[0].Text);
    }

    // ---------------------------------------------------------------------
    // 2. PromptBuilder Tests
    // ---------------------------------------------------------------------

    [Fact]
    public void PromptBuilder_FirstTurn_IncludesSystemRoleContextModeAndDialogue()
    {
        var builder = new PromptBuilder();
        var entries = new[]
        {
            new TranscriptEntry(1, DateTimeOffset.UtcNow, SpeakerChannel.Teacher, "Поясни різницю між TCP і UDP."),
            new TranscriptEntry(2, DateTimeOffset.UtcNow, SpeakerChannel.User, "Хвилинку, подумаю.")
        };

        var prompt = builder.BuildPrompt(
            entries,
            AnswerMode.Short,
            isFirstTurn: true,
            sessionContext: "Комп'ютерні мережі, залік");

        Assert.Contains("асистент-суфлер", prompt);
        Assert.Contains("без жодних списків", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Контекст предмету / теми: Комп'ютерні мережі, залік", prompt);
        Assert.Contains("Коротко", prompt);
        Assert.Contains("[Викладач]: Поясни різницю між TCP і UDP.", prompt);
        Assert.Contains("[Я]: Хвилинку, подумаю.", prompt);
    }

    [Fact]
    public void PromptBuilder_SecondTurn_IsCompactIncrementalUpdate()
    {
        var builder = new PromptBuilder();
        var entries = new[]
        {
            new TranscriptEntry(3, DateTimeOffset.UtcNow, SpeakerChannel.Teacher, "А як працює three-way handshake?")
        };

        var prompt = builder.BuildPrompt(
            entries,
            AnswerMode.Code,
            isFirstTurn: false,
            sessionContext: "Комп'ютерні мережі");

        Assert.DoesNotContain("асистент-суфлер", prompt);
        Assert.DoesNotContain("Контекст предмету / теми", prompt);
        Assert.Contains("Код", prompt);
        Assert.Contains("Нові репліки з останнього запиту:", prompt);
        Assert.Contains("[Викладач]: А як працює three-way handshake?", prompt);
    }

    [Fact]
    public void PromptBuilder_EmptyNewEntriesWithFallback_BuildsReaskInNewMode()
    {
        var builder = new PromptBuilder();
        var recent = new[]
        {
            new TranscriptEntry(5, DateTimeOffset.UtcNow, SpeakerChannel.Teacher, "Що таке поліморфізм у C#?")
        };

        var prompt = builder.BuildPrompt(
            Array.Empty<TranscriptEntry>(),
            AnswerMode.Detailed,
            isFirstTurn: false,
            fallbackRecentEntries: recent);

        Assert.Contains("Детально", prompt);
        Assert.Contains("Нових реплік не було", prompt);
        Assert.Contains("[Викладач]: Що таке поліморфізм у C#?", prompt);
    }

    // ---------------------------------------------------------------------
    // 3. SettingsStore Tests
    // ---------------------------------------------------------------------

    [Fact]
    public void SettingsStore_SaveLoadRoundtrip_AndClampsInvalidValues()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cheetingbar-tests-{Guid.NewGuid():N}");
        var filePath = Path.Combine(tempDir, "settings.json");

        try
        {
            var store = new SettingsStore(filePath);

            // Missing file returns defaults
            var defaults = store.Load();
            Assert.Equal(LlmProvider.Groq, defaults.Provider);
            Assert.Equal(0.88, defaults.OverlayOpacity, 2);

            // Save out-of-range values -> clamped on save and load
            var invalid = new AppSettings
            {
                OverlayOpacity = 0.05,
                OverlayFontSize = 99.0,
                OverlayWidthPercent = 0.95,
                SessionContext = "Алгоритми та структури даних",
                DefaultAnswerMode = AnswerMode.Code,
                CaptureMicrophone = false
            };

            store.Save(invalid);
            Assert.True(File.Exists(filePath));

            var loaded = store.Load();
            Assert.Equal(0.35, loaded.OverlayOpacity, 2);
            Assert.Equal(28.0, loaded.OverlayFontSize, 2);
            Assert.Equal(0.70, loaded.OverlayWidthPercent, 2);
            Assert.Equal("Алгоритми та структури даних", loaded.SessionContext);
            Assert.Equal(AnswerMode.Code, loaded.DefaultAnswerMode);
            Assert.False(loaded.CaptureMicrophone);

            // Corrupt JSON falls back safely to defaults
            File.WriteAllText(filePath, "{ not valid json !!!");
            var recovered = store.Load();
            Assert.Equal(LlmProvider.Groq, recovered.Provider);
            Assert.Equal(0.88, recovered.OverlayOpacity, 2);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    // ---------------------------------------------------------------------
    // 4. Legacy Settings Migration Test (retired Gemini provider & bridgePort)
    // ---------------------------------------------------------------------

    [Fact]
    public void SettingsStore_MigratesLegacyGeminiProviderAndBridgePortWithoutLosingKeys()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cheetingbar-legacy-gem-{Guid.NewGuid():N}");
        var settingsPath = Path.Combine(tempDir, "settings.json");

        try
        {
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(settingsPath, """
                {
                  "provider": "Gemini",
                  "bridgePort": 17892,
                  "groqApiKey": "gsk_preserved_key",
                  "openRouterApiKey": "sk-or-preserved-key",
                  "sessionContext": "Бази даних"
                }
                """);

            var loaded = new SettingsStore(settingsPath).Load();

            Assert.Equal(LlmProvider.Groq, loaded.Provider);
            Assert.Equal("gsk_preserved_key", loaded.GroqApiKey);
            Assert.Equal("sk-or-preserved-key", loaded.OpenRouterApiKey);
            Assert.Equal("Бази даних", loaded.SessionContext);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    // ---------------------------------------------------------------------
    // 5. AssistantOrchestrator Tests (with fakes)
    // ---------------------------------------------------------------------

    [Fact]
    public async Task AssistantOrchestrator_FlushesBeforeAsk_SendsIncrementally_AndPurgesOnNewChat()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cheetingbar-orch-{Guid.NewGuid():N}");
        var settingsPath = Path.Combine(tempDir, "settings.json");

        try
        {
            var settingsStore = new SettingsStore(settingsPath);
            settingsStore.Save(new AppSettings
            {
                Provider = LlmProvider.OpenRouter,
                OpenRouterApiKey = "sk-or-test",
                GroqApiKey = "gsk_test",
                SessionContext = "Операційні системи",
                DefaultAnswerMode = AnswerMode.Short
            });

            var fakeAudio = new FakeAudioPipeline();
            var fakeGroq = new FakeGroqLlmBridge();
            var fakeOpenRouter = new FakeOpenRouterBridge();
            var fakeCatalog = new FakeModelCatalogService();

            await using var orchestrator = new AssistantOrchestrator(
                fakeAudio, fakeGroq, fakeOpenRouter, settingsStore, fakeCatalog);

            var errors = new List<string>();
            var answerUpdates = new List<AnswerStreamUpdate>();
            orchestrator.ErrorOccurred += errors.Add;
            orchestrator.AnswerUpdated += answerUpdates.Add;

            await orchestrator.StartAsync();
            Assert.True(fakeOpenRouter.Started);
            Assert.True(fakeAudio.IsRunning);

            // Teacher starts speaking; tail sentence arrives only when FlushPendingSpeechAsync is invoked
            fakeAudio.EmitUtterance(SpeakerChannel.Teacher, "Розкажи про процеси");
            fakeAudio.OnFlush = () => fakeAudio.EmitUtterance(SpeakerChannel.Teacher, "та потоки в ОС.");

            await orchestrator.AskNowAsync();

            Assert.Equal(1, fakeAudio.FlushCount);
            Assert.Single(fakeOpenRouter.SentAsks);
            var firstAsk = fakeOpenRouter.SentAsks[0];
            Assert.True(firstAsk.IsNewSession);
            Assert.Contains("Операційні системи", firstAsk.SystemPrompt);
            Assert.Contains("[Викладач]: Розкажи про процеси", firstAsk.Prompt);
            Assert.Contains("[Викладач]: та потоки в ОС.", firstAsk.Prompt);

            // Second question -> incremental only (does NOT repeat earlier utterances or system prompt)
            fakeAudio.OnFlush = null;
            fakeAudio.EmitUtterance(SpeakerChannel.Teacher, "А що таке deadlock?");

            await orchestrator.AskNowAsync();

            Assert.Equal(2, fakeOpenRouter.SentAsks.Count);
            var secondAsk = fakeOpenRouter.SentAsks[1];
            Assert.False(secondAsk.IsNewSession);
            Assert.DoesNotContain("Розкажи про процеси", secondAsk.Prompt);
            Assert.Contains("[Викладач]: А що таке deadlock?", secondAsk.Prompt);

            // Switch mode to Detailed and press Ask again with no new speech -> re-ask using recent fallback
            orchestrator.CurrentMode = AnswerMode.Detailed;
            await orchestrator.AskNowAsync();

            Assert.Equal(3, fakeOpenRouter.SentAsks.Count);
            var thirdAsk = fakeOpenRouter.SentAsks[2];
            Assert.False(thirdAsk.IsNewSession);
            Assert.Contains("Детально", thirdAsk.Prompt);
            Assert.Contains("А що таке deadlock?", thirdAsk.Prompt);

            // StartNewChat -> purges RAM transcript, emits cleared update, calls bridge SendNewChatAsync
            await orchestrator.StartNewChatAsync();
            Assert.Equal(1, fakeOpenRouter.NewChatCalls);
            Assert.Contains(answerUpdates, u => u.FullText == string.Empty && u.IsFinal);

            // Asking immediately after purge should report empty buffer and NOT send to bridge
            await orchestrator.AskNowAsync();
            Assert.Equal(3, fakeOpenRouter.SentAsks.Count);
            Assert.Contains(errors, e => e.Contains("немає розпізнаних реплік", StringComparison.OrdinalIgnoreCase));

            // New speech after StartNewChat starts a fresh session (isNewSession == true)
            fakeAudio.EmitUtterance(SpeakerChannel.Teacher, "Нова тема: віртуальна пам'ять.");
            await orchestrator.AskNowAsync();

            Assert.Equal(4, fakeOpenRouter.SentAsks.Count);
            Assert.True(fakeOpenRouter.SentAsks[3].IsNewSession);
            Assert.Contains("віртуальна пам'ять", fakeOpenRouter.SentAsks[3].Prompt);
            Assert.DoesNotContain("deadlock", fakeOpenRouter.SentAsks[3].Prompt);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AssistantOrchestrator_StartAsync_SurfacesAudioFailureWithoutBlockingBridge()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cheetingbar-orch-err-{Guid.NewGuid():N}");
        var settingsPath = Path.Combine(tempDir, "settings.json");

        try
        {
            var settingsStore = new SettingsStore(settingsPath);
            var fakeAudio = new FakeAudioPipeline { ThrowOnStart = new InvalidOperationException("WASAPI device missing") };
            var fakeGroq = new FakeGroqLlmBridge();
            var fakeOpenRouter = new FakeOpenRouterBridge();
            var fakeCatalog = new FakeModelCatalogService();

            await using var orchestrator = new AssistantOrchestrator(
                fakeAudio, fakeGroq, fakeOpenRouter, settingsStore, fakeCatalog);

            var errors = new List<string>();
            orchestrator.ErrorOccurred += errors.Add;

            await orchestrator.StartAsync();

            Assert.True(fakeGroq.Started);
            Assert.Contains(errors, e => e.Contains("WASAPI device missing"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void EchoTranscriptFilter_DetectsSpeakerBleed_AndPreservesRealUserAnswers()
    {
        Assert.True(EchoTranscriptFilter.IsEchoOf(
            "Поясни різницю між TCP і UDP",
            "Поясни різницю між TCP і UDP протоколами, будь ласка."));

        // Slight ASR/inflection drift from muffled laptop speakers
        Assert.True(EchoTranscriptFilter.IsEchoOf(
            "різниця між TCP протоколу та UDP",
            "Яка різниця між TCP протоколом та UDP протоколом?"));

        // Distinct user response must NOT be dropped as echo
        Assert.False(EchoTranscriptFilter.IsEchoOf(
            "TCP гарантує доставку пакетів через тристороннє рукостискання",
            "Яка різниця між TCP і UDP?"));
    }

    [Fact]
    public async Task AssistantOrchestrator_SuppressesForwardAndRetroactiveSpeakerEchoFromUserChannel()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cheetingbar-echo-{Guid.NewGuid():N}");
        var settingsPath = Path.Combine(tempDir, "settings.json");

        try
        {
            var settingsStore = new SettingsStore(settingsPath);
            settingsStore.Save(new AppSettings { Provider = LlmProvider.OpenRouter, OpenRouterApiKey = "sk-or-test", GroqApiKey = "gsk_test" });
            var fakeAudio = new FakeAudioPipeline();
            var fakeGroq = new FakeGroqLlmBridge();
            var fakeOpenRouter = new FakeOpenRouterBridge();
            var fakeCatalog = new FakeModelCatalogService();

            await using var orchestrator = new AssistantOrchestrator(
                fakeAudio, fakeGroq, fakeOpenRouter, settingsStore, fakeCatalog);
            await orchestrator.StartAsync();

            // Case 1 (Forward echo): Teacher speaks, then mic picks up echoed tail
            fakeAudio.EmitUtterance(SpeakerChannel.Teacher, "Що таке нормалізація баз даних?");
            fakeAudio.EmitUtterance(SpeakerChannel.User, "що таке нормалізація бази даних");

            // Case 2 (Retroactive echo): Mic bleed finishes slightly BEFORE loopback emits
            fakeAudio.EmitUtterance(SpeakerChannel.User, "назви третю нормальну форму");
            fakeAudio.EmitUtterance(SpeakerChannel.Teacher, "Назви, будь ласка, третю нормальну форму.");

            // Case 3 (Real user speech): Genuine user answer stays as [Я]
            fakeAudio.EmitUtterance(SpeakerChannel.User, "Це коли немає транзитивних залежностей.");

            await orchestrator.AskNowAsync();

            Assert.Single(fakeOpenRouter.SentAsks);
            var prompt = fakeOpenRouter.SentAsks[0].Prompt;
            Assert.Contains("[Викладач]: Що таке нормалізація баз даних?", prompt);
            Assert.Contains("[Викладач]: Назви, будь ласка, третю нормальну форму.", prompt);
            Assert.Contains("[Я]: Це коли немає транзитивних залежностей.", prompt);
            Assert.DoesNotContain("[Я]: що таке нормалізація", prompt);
            Assert.DoesNotContain("[Я]: назви третю нормальну форму", prompt);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void SettingsStore_MigratesLegacyAltHotkeysToNumpadPreset()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cheetingbar-migrate-{Guid.NewGuid():N}");
        var settingsPath = Path.Combine(tempDir, "settings.json");

        try
        {
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(settingsPath, """
                {
                  "overlayOpacity": 0.91,
                  "overlayWidthPercent": 0.4,
                  "hotkeys": {
                    "ask": "Alt+Q",
                    "toggleVisibility": "Alt+H",
                    "toggleClickThrough": "Alt+T",
                    "cycleMode": "Alt+M",
                    "newChat": "Alt+N",
                    "togglePause": "Alt+P",
                    "scrollUp": "Alt+Up",
                    "scrollDown": "Alt+Down"
                  }
                }
                """);

            var store = new SettingsStore(settingsPath);
            var loaded = store.Load();

            Assert.Equal(0.91, loaded.OverlayOpacity, precision: 2);
            Assert.Equal(0.4, loaded.OverlayWidthPercent, precision: 2);
            Assert.Equal("NumPad5", loaded.Hotkeys.Ask);
            Assert.Equal("NumPad0", loaded.Hotkeys.ToggleVisibility);
            Assert.Equal("NumPadDecimal", loaded.Hotkeys.ToggleClickThrough);
            Assert.Equal("NumPad6", loaded.Hotkeys.CycleMode);
            Assert.Equal("NumPadMultiply", loaded.Hotkeys.NewChat);
            Assert.Equal("NumPad4", loaded.Hotkeys.TogglePause);
            Assert.Equal("NumPad8", loaded.Hotkeys.ScrollUp);
            Assert.Equal("NumPad2", loaded.Hotkeys.ScrollDown);
            Assert.True(loaded.SuppressMicDuringSystemAudio);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    // ---------------------------------------------------------------------
    // 6. Groq / OpenRouter Provider Switching & DPAPI Settings Tests
    // ---------------------------------------------------------------------

    [Fact]
    public void SettingsStore_EncryptsApiKeysWithDpapi_AndNormalizesCloudSettings()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cheetingbar-cloud-cfg-{Guid.NewGuid():N}");
        var filePath = Path.Combine(tempDir, "settings.json");

        try
        {
            var store = new SettingsStore(filePath);
            store.Save(new AppSettings
            {
                Provider = LlmProvider.OpenRouter,
                OpenRouterApiKey = "  sk-or-v1-secret-test-key  ",
                OpenRouterLlmModel = "  deepseek/deepseek-r1-0528:free  ",
                OpenRouterReasoningEffort = ReasoningEffortLevel.None,
                SttProvider = SttProvider.Groq,
                GroqApiKey = "  gsk_secret_groq_key  ",
                GroqSttModel = "whisper-large-v3-turbo",
                SttLanguage = "UK"
            });

            // On Windows, raw settings.json must NOT store plaintext API keys
            var rawJson = File.ReadAllText(filePath);
            if (OperatingSystem.IsWindows())
            {
                Assert.DoesNotContain("sk-or-v1-secret-test-key", rawJson);
                Assert.DoesNotContain("gsk_secret_groq_key", rawJson);
                Assert.Contains(WindowsSecretProtector.EncryptedPrefix, rawJson);
            }

            var loaded = store.Load();
            Assert.Equal(LlmProvider.OpenRouter, loaded.Provider);
            Assert.Equal("sk-or-v1-secret-test-key", loaded.OpenRouterApiKey);
            Assert.Equal("deepseek/deepseek-r1-0528:free", loaded.OpenRouterLlmModel);
            Assert.Equal(ReasoningEffortLevel.None, loaded.OpenRouterReasoningEffort);
            Assert.Equal(SttProvider.Groq, loaded.SttProvider);
            Assert.Equal("gsk_secret_groq_key", loaded.GroqApiKey);
            Assert.Equal("whisper-large-v3-turbo", loaded.GroqSttModel);
            Assert.Equal("uk", loaded.SttLanguage);

            // Blank models & "auto" / unsupported language normalize safely to UK/EN defaults
            store.Save(new AppSettings
            {
                OpenRouterLlmModel = "",
                GroqSttModel = "   ",
                SttLanguage = "auto"
            });

            var fallback = store.Load();
            Assert.Equal(AppSettings.DefaultOpenRouterLlmModel, fallback.OpenRouterLlmModel);
            Assert.Equal(AppSettings.DefaultGroqSttModel, fallback.GroqSttModel);
            Assert.Equal(AppSettings.DefaultSttLanguage, fallback.SttLanguage);

            // Only "uk" and "en" are allowed; unsupported languages (e.g. Spanish/Russian) normalize to "uk"
            store.Save(new AppSettings { SttLanguage = "es" });
            Assert.Equal("uk", store.Load().SttLanguage);

            store.Save(new AppSettings { SttLanguage = "en-US" });
            Assert.Equal("en", store.Load().SttLanguage);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AssistantOrchestrator_SwitchesBetweenGroqAndOpenRouter_AndRoutesRequests()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cheetingbar-switch-{Guid.NewGuid():N}");
        var settingsPath = Path.Combine(tempDir, "settings.json");

        try
        {
            var settingsStore = new SettingsStore(settingsPath);
            settingsStore.Save(new AppSettings
            {
                Provider = LlmProvider.OpenRouter,
                OpenRouterApiKey = "sk-or-v1-abc",
                OpenRouterLlmModel = "meta-llama/llama-3.3-70b-instruct:free",
                OpenRouterReasoningEffort = ReasoningEffortLevel.Low,
                GroqApiKey = "gsk_123",
                SessionContext = "Алгоритми"
            });

            var fakeAudio = new FakeAudioPipeline();
            var fakeGroq = new FakeGroqLlmBridge();
            var fakeOpenRouter = new FakeOpenRouterBridge();
            var fakeCatalog = new FakeModelCatalogService();

            await using var orchestrator = new AssistantOrchestrator(
                fakeAudio, fakeGroq, fakeOpenRouter, settingsStore, fakeCatalog);

            var providerEvents = new List<LlmProvider>();
            orchestrator.ProviderChanged += providerEvents.Add;

            await orchestrator.StartAsync();
            Assert.Equal(LlmProvider.OpenRouter, orchestrator.CurrentProvider);
            Assert.True(fakeOpenRouter.Started);
            Assert.False(fakeGroq.Started);

            fakeAudio.EmitUtterance(SpeakerChannel.Teacher, "Що таке швидке сортування?");
            await orchestrator.AskNowAsync();
            Assert.Single(fakeOpenRouter.SentAsks);
            Assert.Empty(fakeGroq.SentAsks);

            // Switch to Groq -> stops OpenRouter, starts Groq, persists setting, resets session context
            await orchestrator.SwitchProviderAsync(LlmProvider.Groq);
            Assert.Equal(LlmProvider.Groq, orchestrator.CurrentProvider);
            Assert.False(fakeOpenRouter.Started);
            Assert.True(fakeGroq.Started);
            Assert.Equal(LlmProvider.Groq, settingsStore.Load().Provider);

            // Re-asking immediately with no new speech sends full first-turn prompt to Groq
            await orchestrator.AskNowAsync();
            Assert.Single(fakeGroq.SentAsks);
            Assert.True(fakeGroq.SentAsks[0].IsNewSession);
            Assert.Contains("Алгоритми", fakeGroq.SentAsks[0].SystemPrompt);
            Assert.Contains("швидке сортування", fakeGroq.SentAsks[0].Prompt);

            // Switch back to OpenRouter and update reasoning effort -> reconfigures and clears chat
            await orchestrator.SwitchProviderAsync(LlmProvider.OpenRouter);
            Assert.Equal(LlmProvider.OpenRouter, orchestrator.CurrentProvider);
            Assert.True(fakeOpenRouter.Started);
            Assert.False(fakeGroq.Started);
            Assert.Equal(new[] { LlmProvider.Groq, LlmProvider.OpenRouter }, providerEvents);

            var updated = orchestrator.Settings.Clone();
            updated.OpenRouterReasoningEffort = ReasoningEffortLevel.High;
            await orchestrator.UpdateSettingsAsync(updated);
            Assert.Equal(ReasoningEffortLevel.High, fakeOpenRouter.ConfiguredEffort);
            Assert.True(fakeOpenRouter.NewChatCalls >= 1);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PrepContext_IncludedInFirstTurn_Persisted_AndResetsSessionOnUpdate()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"cheetingbar-prep-{Guid.NewGuid():N}");
        var settingsPath = Path.Combine(tempDir, "settings.json");

        try
        {
            var settingsStore = new SettingsStore(settingsPath);
            settingsStore.Save(new AppSettings
            {
                Provider = LlmProvider.OpenRouter,
                OpenRouterApiKey = "sk-or-prep",
                GroqApiKey = "gsk_prep",
                SessionContext = "Захист курсової з PostgreSQL",
                PrepExpectedQuestions = "B-Tree індекси, рівні ізоляції транзакцій",
                PrepTeacherPreferences = "Без води, з точними термінами і коротким прикладом"
            });

            var loaded = settingsStore.Load();
            Assert.True(loaded.HasPrepContext);
            Assert.Equal("B-Tree індекси, рівні ізоляції транзакцій", loaded.PrepExpectedQuestions);
            Assert.Equal("Без води, з точними термінами і коротким прикладом", loaded.PrepTeacherPreferences);

            var fakeAudio = new FakeAudioPipeline();
            var fakeGroq = new FakeGroqLlmBridge();
            var fakeOpenRouter = new FakeOpenRouterBridge();
            var fakeCatalog = new FakeModelCatalogService();

            await using var orchestrator = new AssistantOrchestrator(
                fakeAudio, fakeGroq, fakeOpenRouter, settingsStore, fakeCatalog);
            await orchestrator.StartAsync();

            fakeAudio.EmitUtterance(SpeakerChannel.Teacher, "Розкажи про рівні ізоляції.");
            await orchestrator.AskNowAsync();

            Assert.Single(fakeOpenRouter.SentAsks);
            Assert.True(fakeOpenRouter.SentAsks[0].IsNewSession);
            Assert.Contains("Захист курсової з PostgreSQL", fakeOpenRouter.SentAsks[0].SystemPrompt);
            Assert.Contains("B-Tree індекси, рівні ізоляції транзакцій", fakeOpenRouter.SentAsks[0].SystemPrompt);
            Assert.Contains("Без води, з точними термінами і коротким прикладом", fakeOpenRouter.SentAsks[0].SystemPrompt);

            // Update prep preferences -> next AskNowAsync carries updated prep ephemerally in SystemPrompt without wiping chat history
            var updated = orchestrator.Settings.Clone();
            updated.PrepTeacherPreferences = "Додавай приклади SQL-запитів";
            await orchestrator.UpdateSettingsAsync(updated);

            await orchestrator.AskNowAsync();
            Assert.Equal(2, fakeOpenRouter.SentAsks.Count);
            Assert.False(fakeOpenRouter.SentAsks[1].IsNewSession);
            Assert.Contains("Додавай приклади SQL-запитів", fakeOpenRouter.SentAsks[1].SystemPrompt);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    // ---------------------------------------------------------------------
    // Helpers & Fakes
    // ---------------------------------------------------------------------

    private sealed class FakeAudioPipeline : ISpeechTranscriptionPipeline
    {
        public bool IsRunning { get; private set; }
        public bool IsPaused { get; private set; }
        public string ActiveBackend => "FakeVulkan";
        public string? LastError { get; private set; }
        public int FlushCount { get; private set; }
        public Action? OnFlush { get; set; }
        public Exception? ThrowOnStart { get; set; }

        public event Action<SpeakerChannel, string>? UtteranceTranscribed;
        public event Action<string>? StatusChanged;
        public event Action<string>? ErrorOccurred;

        public void EmitUtterance(SpeakerChannel channel, string text) => UtteranceTranscribed?.Invoke(channel, text);

        public IReadOnlyList<AudioDeviceInfo> GetOutputDevices() => new[]
        {
            new AudioDeviceInfo("out-1", "Speakers", true)
        };

        public IReadOnlyList<AudioDeviceInfo> GetInputDevices() => new[]
        {
            new AudioDeviceInfo("in-1", "Microphone", true)
        };

        public Task StartAsync(AppSettings settings, CancellationToken ct = default)
        {
            if (ThrowOnStart is not null)
            {
                LastError = ThrowOnStart.Message;
                ErrorOccurred?.Invoke(ThrowOnStart.Message);
                throw ThrowOnStart;
            }

            IsRunning = true;
            StatusChanged?.Invoke("Слухаю");
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            IsRunning = false;
            return Task.CompletedTask;
        }

        public void SetPaused(bool paused)
        {
            IsPaused = paused;
        }

        public Task FlushPendingSpeechAsync(CancellationToken ct = default)
        {
            FlushCount++;
            OnFlush?.Invoke();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            IsRunning = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeOpenRouterBridge : IOpenRouterBridge
    {
        public bool Started { get; private set; }
        public int StartCount { get; private set; }
        public int NewChatCalls { get; private set; }
        public string ConfiguredApiKey { get; private set; } = string.Empty;
        public string ConfiguredModel { get; private set; } = AppSettings.DefaultOpenRouterLlmModel;
        public ReasoningEffortLevel ConfiguredEffort { get; private set; } = ReasoningEffortLevel.Auto;
        public List<(string Prompt, string? SystemPrompt, bool IsNewSession)> SentAsks { get; } = new();

        public BridgeStatus CurrentStatus { get; private set; } = new(
            BridgeConnectionState.Ready,
            IsConnected: true,
            ActiveModel: AppSettings.DefaultOpenRouterLlmModel,
            Busy: false,
            Message: "OpenRouter (free)");

        public event Action<BridgeStatus>? StatusChanged;
        public event Action<AnswerStreamUpdate>? AnswerUpdated;
        public event Action<string, string, string>? ErrorReceived;

        public void Configure(string apiKey, string model, ReasoningEffortLevel reasoningEffort)
        {
            ConfiguredApiKey = apiKey;
            ConfiguredModel = model;
            ConfiguredEffort = reasoningEffort;
        }

        public Task StartAsync(CancellationToken ct = default)
        {
            Started = true;
            StartCount++;
            StatusChanged?.Invoke(CurrentStatus);
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            Started = false;
            return Task.CompletedTask;
        }

        public Task<string> SendAskAsync(string prompt, bool isNewSession, CancellationToken ct = default) =>
            SendAskAsync(prompt, isNewSession, null, null, null, ct);

        public Task<string> SendAskAsync(
            string prompt,
            bool isNewSession,
            CapturedScreenImage? image,
            string? systemPrompt,
            string? historyPrompt,
            CancellationToken ct = default)
        {
            SentAsks.Add((prompt, systemPrompt, isNewSession));
            var id = $"or-{SentAsks.Count}";
            AnswerUpdated?.Invoke(new AnswerStreamUpdate(id, "Тестова відповідь OpenRouter", IsFinal: true, ElapsedMs: 80));
            return Task.FromResult(id);
        }

        public Task<bool> SendNewChatAsync(CancellationToken ct = default)
        {
            NewChatCalls++;
            return Task.FromResult(true);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void SimulateError(string reqId, string code, string message)
            => ErrorReceived?.Invoke(reqId, code, message);
    }

    private sealed class FakeGroqLlmBridge : IGroqLlmBridge
    {
        public bool Started { get; private set; }
        public int NewChatCalls { get; private set; }
        public string ConfiguredApiKey { get; private set; } = string.Empty;
        public string ConfiguredModel { get; private set; } = AppSettings.DefaultGroqLlmModel;
        public ReasoningEffortLevel ConfiguredEffort { get; private set; } = ReasoningEffortLevel.None;
        public List<(string Prompt, string? SystemPrompt, bool IsNewSession)> SentAsks { get; } = new();

        public BridgeStatus CurrentStatus { get; private set; } = new(
            BridgeConnectionState.Ready,
            IsConnected: true,
            ActiveModel: AppSettings.DefaultGroqLlmModel,
            Busy: false,
            Message: "Groq (llama-3.3-70b-versatile)");

        public event Action<BridgeStatus>? StatusChanged;
        public event Action<AnswerStreamUpdate>? AnswerUpdated;
        public event Action<string, string, string>? ErrorReceived;

        public void Configure(string apiKey, string model, ReasoningEffortLevel reasoningEffort)
        {
            ConfiguredApiKey = apiKey;
            ConfiguredModel = model;
            ConfiguredEffort = reasoningEffort;
        }

        public Task StartAsync(CancellationToken ct = default)
        {
            Started = true;
            StatusChanged?.Invoke(CurrentStatus);
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            Started = false;
            return Task.CompletedTask;
        }

        public Task<string> SendAskAsync(string prompt, bool isNewSession, CancellationToken ct = default) =>
            SendAskAsync(prompt, isNewSession, null, null, null, ct);

        public Task<string> SendAskAsync(
            string prompt,
            bool isNewSession,
            CapturedScreenImage? image,
            string? systemPrompt,
            string? historyPrompt,
            CancellationToken ct = default)
        {
            SentAsks.Add((prompt, systemPrompt, isNewSession));
            var id = $"groq-{SentAsks.Count}";
            AnswerUpdated?.Invoke(new AnswerStreamUpdate(id, "Тестова відповідь Groq", IsFinal: true, ElapsedMs: 30));
            return Task.FromResult(id);
        }

        public Task<bool> SendNewChatAsync(CancellationToken ct = default)
        {
            NewChatCalls++;
            return Task.FromResult(true);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void SimulateError(string reqId, string code, string message)
            => ErrorReceived?.Invoke(reqId, code, message);
    }

    private sealed class FakeModelCatalogService : IOpenRouterModelCatalogService
    {
        public Task<OpenRouterCatalogSnapshot> GetCatalogAsync(
            string? apiKey = null,
            bool forceRefresh = false,
            CancellationToken ct = default)
            => Task.FromResult(OpenRouterModelCatalogService.CreateFallbackSnapshot());

        public Task<IReadOnlyList<GroqModelInfo>> GetGroqChatModelsAsync(
            string? apiKey = null,
            bool forceRefresh = false,
            CancellationToken ct = default)
            => Task.FromResult(OpenRouterModelCatalogService.CreateFallbackGroqModels());

        public Task<ApiConnectionCheckResult> TestOpenRouterKeyAsync(string apiKey, CancellationToken ct = default)
            => Task.FromResult(new ApiConnectionCheckResult(!string.IsNullOrWhiteSpace(apiKey), "OK"));

        public Task<ApiConnectionCheckResult> TestGroqKeyAsync(string apiKey, CancellationToken ct = default)
            => Task.FromResult(new ApiConnectionCheckResult(!string.IsNullOrWhiteSpace(apiKey), "OK"));
    }
}
