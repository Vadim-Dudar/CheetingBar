using System.Net;
using System.Text.Json;
using CheetingBar.Core.Bridge;
using CheetingBar.Core.Interfaces;
using CheetingBar.Core.Models;
using CheetingBar.Core.Orchestration;
using CheetingBar.Core.Transcript;

namespace CheetingBar.Tests;

public sealed class CodeModeScreenCaptureTests
{
    private static readonly CapturedScreenImage SampleImage = new(
        JpegBytes: new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 },
        Width: 1280,
        Height: 720);

    [Fact]
    public void PromptBuilder_AllowsScreenshotOnly_AndCombinesWithTranscript()
    {
        var builder = new PromptBuilder();

        string directImageOnly = builder.BuildPrompt(
            Array.Empty<TranscriptEntry>(),
            AnswerMode.Code,
            isFirstTurn: false,
            hasScreenImage: true);

        Assert.Contains("До запиту додано скріншот екрана", directImageOnly);

        var entries = new[]
        {
            new TranscriptEntry(1, DateTimeOffset.UtcNow, SpeakerChannel.Teacher, "Оптимізуй цей цикл до O(n).")
        };
        string combined = builder.BuildPrompt(
            entries,
            AnswerMode.Code,
            isFirstTurn: true,
            hasScreenImage: true);

        Assert.Contains("[Викладач]: Оптимізуй цей цикл до O(n).", combined);
        Assert.Contains("До запиту додано скріншот екрана", combined);
    }

    [Theory]
    [InlineData("meta-llama/llama-4-scout-17b-16e-instruct", true)]
    [InlineData("meta-llama/llama-4-maverick-17b-128e-instruct", true)]
    [InlineData("qwen/qwen3.8-27b", true)]
    [InlineData("openai/gpt-oss-120b", false)]
    [InlineData("openai/gpt-oss-20b", false)]
    [InlineData("qwen/qwen3-32b", false)]
    [InlineData("llama-3.3-70b-versatile", false)]
    public void GroqLlmBridge_IdentifiesVisionModelsAccurately(string modelId, bool expected)
    {
        Assert.Equal(expected, GroqLlmBridge.IsKnownVisionModel(modelId));
    }

    [Fact]
    public void OpenRouterCatalog_ParseModels_DetectsSupportsVisionAndFormatsDisplayLabel()
    {
        string json = """
        {
          "data": [
            {
              "id": "z-ai/glm-4.6v-flash:free",
              "name": "GLM 4.6V Flash",
              "context_length": 131072,
              "pricing": { "prompt": "0", "completion": "0" },
              "architecture": { "input_modalities": ["text", "image"] }
            },
            {
              "id": "vendor/modality-vision:free",
              "name": "Modality Vision",
              "context_length": 65536,
              "pricing": { "prompt": "0", "completion": "0" },
              "architecture": { "modality": "text+image->text" }
            },
            {
              "id": "meta-llama/llama-3.3-70b-instruct:free",
              "name": "Llama 3.3 70B",
              "context_length": 131072,
              "pricing": { "prompt": "0", "completion": "0" },
              "architecture": { "input_modalities": ["text"] }
            }
          ]
        }
        """;

        var models = OpenRouterModelCatalogService.ParseModels(json, isFromTranscriptionQuery: false);

        var glm = models.Single(m => m.Id == "z-ai/glm-4.6v-flash:free");
        Assert.True(glm.SupportsVision);
        Assert.StartsWith("[FREE] [Vision] ", glm.DisplayLabel);

        var modalityModel = models.Single(m => m.Id == "vendor/modality-vision:free");
        Assert.True(modalityModel.SupportsVision);
        Assert.Contains("[Vision]", modalityModel.DisplayLabel);

        var textOnly = models.Single(m => m.Id == "meta-llama/llama-3.3-70b-instruct:free");
        Assert.False(textOnly.SupportsVision);
        Assert.DoesNotContain("[Vision]", textOnly.DisplayLabel);
    }

    [Fact]
    public void FallbackCatalogs_MarkVisionModels()
    {
        var fallbackGroq = OpenRouterModelCatalogService.CreateFallbackGroqModels();
        Assert.Contains(fallbackGroq, m => m.Id == "meta-llama/llama-4-scout-17b-16e-instruct" && m.SupportsVision);
        Assert.Contains(fallbackGroq, m => m.Id == "openai/gpt-oss-120b" && !m.SupportsVision);
        Assert.Contains(fallbackGroq, m => m.Id == "qwen/qwen3-32b" && !m.SupportsVision);

        var fallbackOr = OpenRouterModelCatalogService.CreateFallbackSnapshot();
        Assert.Contains(fallbackOr.LlmModels, m => m.Id == "google/gemma-4-31b-it:free" && m.SupportsVision);
        Assert.Contains(fallbackOr.LlmModels, m => m.Id == "nvidia/nemotron-3-nano-omni-30b-a3b-reasoning:free" && m.SupportsVision);
    }

    [Fact]
    public async Task GroqLlmBridge_SerializesMultimodalImage_AndDoesNotKeepBase64InHistory()
    {
        var capturedPayloads = new List<string>();
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedPayloads.Add(await req.Content!.ReadAsStringAsync(ct));
            return TestHttp.Sse("data: {\"choices\":[{\"delta\":{\"content\":\"Рішення\"}}]}\n\ndata: [DONE]\n\n");
        });

        using var http = new HttpClient(handler);
        var bridge = new GroqLlmBridge(http);
        bridge.Configure("gsk_test", "meta-llama/llama-4-scout-17b-16e-instruct", ReasoningEffortLevel.None);

        var t1 = await bridge.SendAskAsync("Розв'яжи задачу", isNewSession: true, SampleImage);
        var t2 = await bridge.SendAskAsync("Поясни складність", isNewSession: false, image: null);

        Assert.False(string.IsNullOrWhiteSpace(t1));
        Assert.False(string.IsNullOrWhiteSpace(t2));
        Assert.Equal(2, capturedPayloads.Count);

        using var doc1 = JsonDocument.Parse(capturedPayloads[0]);
        var msg1Content = doc1.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal(JsonValueKind.Array, msg1Content.ValueKind);
        Assert.Equal("image_url", msg1Content[1].GetProperty("type").GetString());
        Assert.StartsWith("data:image/jpeg;base64,", msg1Content[1].GetProperty("image_url").GetProperty("url").GetString());

        // Turn 2 history must only contain text strings, never base64 image data.
        Assert.DoesNotContain("data:image/jpeg;base64,", capturedPayloads[1]);
    }

    [Fact]
    public async Task OpenRouterLlmBridge_SerializesMultimodalImage_AndDoesNotKeepBase64InHistory()
    {
        var capturedPayloads = new List<string>();
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedPayloads.Add(await req.Content!.ReadAsStringAsync(ct));
            return TestHttp.Sse("data: {\"choices\":[{\"delta\":{\"content\":\"Рішення OpenRouter\"}}]}\n\ndata: [DONE]\n\n");
        });

        using var http = new HttpClient(handler);
        var bridge = new OpenRouterLlmBridge(http);
        bridge.Configure("sk-or-test", "z-ai/glm-4.6v-flash:free", ReasoningEffortLevel.None);

        var t1 = await bridge.SendAskAsync("Розв'яжи задачу зі скріншота", isNewSession: true, SampleImage);
        var t2 = await bridge.SendAskAsync("Яка складність по пам'яті?", isNewSession: false, image: null);

        Assert.False(string.IsNullOrWhiteSpace(t1));
        Assert.False(string.IsNullOrWhiteSpace(t2));
        Assert.Equal(2, capturedPayloads.Count);

        using var doc1 = JsonDocument.Parse(capturedPayloads[0]);
        var msg1Content = doc1.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal(JsonValueKind.Array, msg1Content.ValueKind);
        Assert.Equal("text", msg1Content[0].GetProperty("type").GetString());
        Assert.Equal("image_url", msg1Content[1].GetProperty("type").GetString());
        Assert.StartsWith("data:image/jpeg;base64,", msg1Content[1].GetProperty("image_url").GetProperty("url").GetString());

        // Turn 2 must NOT retain base64 image data in history.
        Assert.DoesNotContain("data:image/jpeg;base64,", capturedPayloads[1]);
    }

    [Fact]
    public async Task OpenRouterLlmBridge_ThrowsVisionNotSupportedException_WithoutPollutingReasoningCache()
    {
        var capturedPayloads = new List<string>();
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            string body = await req.Content!.ReadAsStringAsync(ct);
            capturedPayloads.Add(body);
            if (body.Contains("image_url", StringComparison.Ordinal))
            {
                return TestHttp.Json("""{"error":{"message":"No endpoints found that support image input"}}""", HttpStatusCode.NotFound);
            }

            return TestHttp.Sse("data: {\"choices\":[{\"delta\":{\"content\":\"OK\"}}]}\n\ndata: [DONE]\n\n");
        });

        using var http = new HttpClient(handler);
        var bridge = new OpenRouterLlmBridge(http);
        bridge.Configure("sk-or-test", "deepseek/deepseek-r1:free", ReasoningEffortLevel.Low);

        var ex = await Assert.ThrowsAsync<VisionNotSupportedException>(() =>
            bridge.SendAskAsync("Solve", isNewSession: true, SampleImage));

        Assert.Equal("deepseek/deepseek-r1:free", ex.Model);
        Assert.Contains("[Vision]", ex.Message);
        Assert.Single(capturedPayloads); // Must NOT retry reasoning fallback on vision error

        // Subsequent text-only request must still include reasoning (cache not polluted).
        await bridge.SendAskAsync("Text only", isNewSession: true, image: null);
        Assert.Equal(2, capturedPayloads.Count);
        Assert.Contains("\"reasoning\"", capturedPayloads[1]);
    }

    [Fact]
    public async Task GroqLlmBridge_ThrowsVisionNotSupportedException_WithoutPollutingReasoningCache()
    {
        var capturedPayloads = new List<string>();
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            string body = await req.Content!.ReadAsStringAsync(ct);
            capturedPayloads.Add(body);
            if (body.Contains("image_url", StringComparison.Ordinal))
            {
                return TestHttp.Json("""{"error":{"message":"image_url is not supported for this model"}}""", HttpStatusCode.BadRequest);
            }

            return TestHttp.Sse("data: {\"choices\":[{\"delta\":{\"content\":\"OK\"}}]}\n\ndata: [DONE]\n\n");
        });

        using var http = new HttpClient(handler);
        var bridge = new GroqLlmBridge(http);
        bridge.Configure("gsk_test", "openai/gpt-oss-120b", ReasoningEffortLevel.Low);

        var ex = await Assert.ThrowsAsync<VisionNotSupportedException>(() =>
            bridge.SendAskAsync("Solve", isNewSession: true, SampleImage));

        Assert.Equal("openai/gpt-oss-120b", ex.Model);
        Assert.Contains("[Vision]", ex.Message);
        Assert.Single(capturedPayloads);

        await bridge.SendAskAsync("Text only", isNewSession: true, image: null);
        Assert.Equal(2, capturedPayloads.Count);
        Assert.Contains("\"reasoning_effort\"", capturedPayloads[1]);
    }

    [Fact]
    public async Task Orchestrator_CodeMode_SendsDirectImageToOpenRouterAndGroq()
    {
        // OpenRouter direct single-hop Vision
        var orSettings = new InMemorySettingsStore(new AppSettings
        {
            Provider = LlmProvider.OpenRouter,
            OpenRouterApiKey = "sk-or-test",
            OpenRouterLlmModel = "z-ai/glm-4.6v-flash:free",
            DefaultAnswerMode = AnswerMode.Code,
            CaptureScreenInCodeMode = true
        });
        var audio1 = new FakeAudioPipeline();
        var groq1 = new RecordingGroqBridge();
        var openRouter1 = new RecordingOpenRouterBridge();
        var capture1 = new FakeScreenCaptureService(SampleImage);

        await using (var orchestrator = new AssistantOrchestrator(
            audio1, groq1, openRouter1, orSettings, new FakeCatalogService(), capture1))
        {
            await orchestrator.AskNowAsync();
        }

        Assert.Equal(1, capture1.CallCount);
        Assert.NotNull(openRouter1.LastImage);
        Assert.Null(groq1.LastImage);

        // Groq direct single-hop Vision
        var groqSettings = new InMemorySettingsStore(new AppSettings
        {
            Provider = LlmProvider.Groq,
            GroqApiKey = "gsk_test",
            GroqLlmModel = "meta-llama/llama-4-scout-17b-16e-instruct",
            DefaultAnswerMode = AnswerMode.Code,
            CaptureScreenInCodeMode = true
        });
        var audio2 = new FakeAudioPipeline();
        var groq2 = new RecordingGroqBridge();
        var openRouter2 = new RecordingOpenRouterBridge();
        var capture2 = new FakeScreenCaptureService(SampleImage);

        await using (var orchestrator = new AssistantOrchestrator(
            audio2, groq2, openRouter2, groqSettings, new FakeCatalogService(), capture2))
        {
            await orchestrator.AskNowAsync();
        }

        Assert.Equal(1, capture2.CallCount);
        Assert.NotNull(groq2.LastImage);
        Assert.Null(openRouter2.LastImage);
    }

    [Fact]
    public async Task Orchestrator_CodeMode_VisionNotSupported_RetriesTextOnlyWhenTranscriptExists()
    {
        var settingsStore = new InMemorySettingsStore(new AppSettings
        {
            Provider = LlmProvider.OpenRouter,
            OpenRouterApiKey = "sk-or-test",
            OpenRouterLlmModel = "meta-llama/llama-3.3-70b-instruct:free",
            DefaultAnswerMode = AnswerMode.Code,
            CaptureScreenInCodeMode = true
        });
        var audio = new FakeAudioPipeline();
        var groq = new RecordingGroqBridge();
        var openRouter = new RecordingOpenRouterBridge
        {
            ThrowVisionNotSupportedWhenImagePresent = true
        };
        var capture = new FakeScreenCaptureService(SampleImage);

        var errors = new List<string>();
        await using var orchestrator = new AssistantOrchestrator(
            audio, groq, openRouter, settingsStore, new FakeCatalogService(), capture);
        orchestrator.ErrorOccurred += errors.Add;

        audio.Emit(SpeakerChannel.Teacher, "Напиши бінарний пошук на C#");
        await orchestrator.AskNowAsync();

        Assert.Equal(1, capture.CallCount);
        Assert.Equal(2, openRouter.CallCount);
        Assert.Null(openRouter.LastImage);
        Assert.DoesNotContain("До запиту додано скріншот екрана", openRouter.LastPrompt);
        Assert.Contains(errors, e => e.Contains("[Vision]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Orchestrator_CodeMode_VisionNotSupported_ReportsErrorWithoutRetryWhenNoTranscript()
    {
        var settingsStore = new InMemorySettingsStore(new AppSettings
        {
            Provider = LlmProvider.OpenRouter,
            OpenRouterApiKey = "sk-or-test",
            OpenRouterLlmModel = "meta-llama/llama-3.3-70b-instruct:free",
            DefaultAnswerMode = AnswerMode.Code,
            CaptureScreenInCodeMode = true
        });
        var audio = new FakeAudioPipeline();
        var groq = new RecordingGroqBridge();
        var openRouter = new RecordingOpenRouterBridge
        {
            ThrowVisionNotSupportedWhenImagePresent = true
        };
        var capture = new FakeScreenCaptureService(SampleImage);

        var errors = new List<string>();
        await using var orchestrator = new AssistantOrchestrator(
            audio, groq, openRouter, settingsStore, new FakeCatalogService(), capture);
        orchestrator.ErrorOccurred += errors.Add;

        await orchestrator.AskNowAsync();

        Assert.Equal(1, capture.CallCount);
        Assert.Equal(1, openRouter.CallCount);
        Assert.False(orchestrator.IsStreaming);
        Assert.Contains(errors, e => e.Contains("[Vision]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Orchestrator_ShortMode_DoesNotCaptureScreen()
    {
        var settingsStore = new InMemorySettingsStore(new AppSettings
        {
            Provider = LlmProvider.Groq,
            GroqApiKey = "gsk_test",
            GroqLlmModel = "openai/gpt-oss-120b",
            DefaultAnswerMode = AnswerMode.Short,
            CaptureScreenInCodeMode = true
        });
        var audio = new FakeAudioPipeline();
        var groq = new RecordingGroqBridge();
        var openRouter = new RecordingOpenRouterBridge();
        var catalog = new FakeCatalogService();
        var capture = new FakeScreenCaptureService(SampleImage);

        await using var orchestrator = new AssistantOrchestrator(
            audio, groq, openRouter, settingsStore, catalog, capture);

        audio.Emit(SpeakerChannel.Teacher, "Що таке поліморфізм?");
        await orchestrator.AskNowAsync();

        Assert.Equal(0, capture.CallCount);
        Assert.Null(groq.LastImage);
    }

    private sealed class InMemorySettingsStore : ISettingsStore
    {
        private AppSettings _settings;
        public InMemorySettingsStore(AppSettings initial) => _settings = initial.Clone();
        public string SettingsFilePath => "memory://settings.json";
        public AppSettings Load() => _settings.Clone();
        public void Save(AppSettings settings) => _settings = settings.Clone();
    }

    private sealed class FakeAudioPipeline : ISpeechTranscriptionPipeline
    {
        public bool IsRunning => true;
        public bool IsPaused => false;
        public string ActiveBackend => "Fake";
        public string? LastError => null;
        public event Action<SpeakerChannel, string>? UtteranceTranscribed;
        public event Action<string>? StatusChanged { add { } remove { } }
        public event Action<string>? ErrorOccurred { add { } remove { } }
        public void Emit(SpeakerChannel ch, string text) => UtteranceTranscribed?.Invoke(ch, text);
        public IReadOnlyList<AudioDeviceInfo> GetOutputDevices() => Array.Empty<AudioDeviceInfo>();
        public IReadOnlyList<AudioDeviceInfo> GetInputDevices() => Array.Empty<AudioDeviceInfo>();
        public Task StartAsync(AppSettings settings, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public void SetPaused(bool paused) { }
        public Task FlushPendingSpeechAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingGroqBridge : IGroqLlmBridge
    {
        public string? LastPrompt { get; private set; }
        public CapturedScreenImage? LastImage { get; private set; }
        public int CallCount { get; private set; }
        public BridgeStatus CurrentStatus => BridgeStatus.Initial;
        public event Action<BridgeStatus>? StatusChanged { add { } remove { } }
        public event Action<AnswerStreamUpdate>? AnswerUpdated { add { } remove { } }
        public event Action<string, string, string>? ErrorReceived { add { } remove { } }
        public void Configure(string apiKey, string model, ReasoningEffortLevel reasoningEffort) { }
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public Task<string> SendAskAsync(string prompt, bool isNewSession, CancellationToken ct = default) =>
            SendAskAsync(prompt, isNewSession, null, ct);
        public Task<string> SendAskAsync(string prompt, bool isNewSession, CapturedScreenImage? image, CancellationToken ct = default)
        {
            CallCount++;
            LastPrompt = prompt;
            LastImage = image;
            return Task.FromResult("ok");
        }
        public Task<bool> SendNewChatAsync(CancellationToken ct = default) => Task.FromResult(true);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingOpenRouterBridge : IOpenRouterBridge
    {
        public bool ThrowVisionNotSupportedWhenImagePresent { get; set; }
        public string? LastPrompt { get; private set; }
        public CapturedScreenImage? LastImage { get; private set; }
        public int CallCount { get; private set; }
        public BridgeStatus CurrentStatus => BridgeStatus.Initial;
        public event Action<BridgeStatus>? StatusChanged { add { } remove { } }
        public event Action<AnswerStreamUpdate>? AnswerUpdated { add { } remove { } }
        public event Action<string, string, string>? ErrorReceived { add { } remove { } }
        public void Configure(string apiKey, string model, ReasoningEffortLevel reasoningEffort) { }
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public Task<string> SendAskAsync(string prompt, bool isNewSession, CancellationToken ct = default) =>
            SendAskAsync(prompt, isNewSession, null, ct);
        public Task<string> SendAskAsync(string prompt, bool isNewSession, CapturedScreenImage? image, CancellationToken ct = default)
        {
            CallCount++;
            LastPrompt = prompt;
            LastImage = image;
            if (ThrowVisionNotSupportedWhenImagePresent && image is not null)
            {
                throw new VisionNotSupportedException(
                    "meta-llama/llama-3.3-70b-instruct:free",
                    "Модель «meta-llama/llama-3.3-70b-instruct:free» не підтримує зображення/скріншоти. Обери [Vision] модель.");
            }
            return Task.FromResult("ok");
        }
        public Task<bool> SendNewChatAsync(CancellationToken ct = default) => Task.FromResult(true);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeCatalogService : IOpenRouterModelCatalogService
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

    private sealed class FakeScreenCaptureService(CapturedScreenImage? image) : IScreenCaptureService
    {
        public int CallCount { get; private set; }
        public Task<CapturedScreenImage?> CaptureActiveScreenAsync(CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(image);
        }
    }
}
