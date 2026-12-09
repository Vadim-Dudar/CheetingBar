using System.Net;
using System.Text;
using System.Text.Json;
using CheetingBar.Core.Audio;
using CheetingBar.Core.Bridge;
using CheetingBar.Core.Models;
using CheetingBar.Core.Stt;

namespace CheetingBar.Tests;

public sealed class OpenRouterCloudTests
{
    [Fact]
    public async Task OpenRouterLlmBridge_StreamsSseWithLatencyRouting_AndReasoningEffort()
    {
        string? capturedBody = null;
        string? capturedAuth = null;

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedBody = await req.Content!.ReadAsStringAsync(ct);

            var sse = string.Join("\n", new[]
            {
                ": OPENROUTER PROCESSING",
                "data: {\"choices\":[{\"delta\":{\"reasoning\":\"thinking...\"}}]}",
                "data: {\"choices\":[{\"delta\":{\"content\":\"По суті, \"}}]}",
                "data: {\"choices\":[{\"delta\":{\"content\":\"TCP гарантує доставку.\"}}]}",
                "data: [DONE]",
                ""
            });

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });

        using var httpClient = new HttpClient(handler);
        await using var bridge = new OpenRouterLlmBridge(httpClient);
        bridge.Configure("sk-or-test-key", "deepseek/deepseek-r1-0528:free", ReasoningEffortLevel.Low);
        await bridge.StartAsync();

        var updates = new List<AnswerStreamUpdate>();
        bridge.AnswerUpdated += updates.Add;

        var reqId = await bridge.SendAskAsync("Що таке TCP?", isNewSession: true);

        Assert.False(string.IsNullOrWhiteSpace(reqId));
        Assert.Equal("Bearer sk-or-test-key", capturedAuth);
        Assert.NotNull(capturedBody);

        using var doc = JsonDocument.Parse(capturedBody!);
        var root = doc.RootElement;
        Assert.Equal("deepseek/deepseek-r1-0528:free", root.GetProperty("model").GetString());
        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.Equal("latency", root.GetProperty("provider").GetProperty("sort").GetString());
        Assert.True(root.GetProperty("provider").GetProperty("allow_fallbacks").GetBoolean());
        Assert.Equal("low", root.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.True(root.GetProperty("reasoning").GetProperty("exclude").GetBoolean());

        Assert.Contains(updates, u => !u.IsFinal && u.FullText == "По суті, ");
        Assert.Contains(updates, u => u.IsFinal && u.FullText == "По суті, TCP гарантує доставку.");
    }

    [Fact]
    public async Task OpenRouterLlmBridge_FallsBackAutomatically_WhenReasoningRejectedWith400()
    {
        var bodies = new List<string>();
        int callCount = 0;

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            callCount++;
            bodies.Add(await req.Content!.ReadAsStringAsync(ct));

            if (callCount == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"reasoning.effort=none is unsupported"}}""", Encoding.UTF8, "application/json")
                };
            }

            var sse = "data: {\"choices\":[{\"delta\":{\"content\":\"Готова відповідь\"}}]}\ndata: [DONE]\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });

        using var httpClient = new HttpClient(handler);
        await using var bridge = new OpenRouterLlmBridge(httpClient);
        bridge.Configure("sk-or-key", "some/strict-model:free", ReasoningEffortLevel.None);
        await bridge.StartAsync();

        AnswerStreamUpdate? finalUpdate = null;
        bridge.AnswerUpdated += u => { if (u.IsFinal) finalUpdate = u; };

        await bridge.SendAskAsync("Тест", isNewSession: true);

        Assert.Equal(2, callCount);
        Assert.Contains("\"reasoning\"", bodies[0]);
        Assert.DoesNotContain("\"reasoning\"", bodies[1]);
        Assert.NotNull(finalUpdate);
        Assert.Equal("Готова відповідь", finalUpdate!.FullText);
    }

    [Fact]
    public async Task OpenRouterLlmBridge_MaintainsMultiTurnHistory_AndClearsOnNewChat()
    {
        var messageCounts = new List<int>();

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            messageCounts.Add(doc.RootElement.GetProperty("messages").GetArrayLength());

            var sse = "data: {\"choices\":[{\"delta\":{\"content\":\"Відповідь\"}}]}\ndata: [DONE]\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });

        using var httpClient = new HttpClient(handler);
        await using var bridge = new OpenRouterLlmBridge(httpClient);
        bridge.Configure("sk-or-key", "openrouter/free", ReasoningEffortLevel.Auto);
        await bridge.StartAsync();

        await bridge.SendAskAsync("Перше питання", isNewSession: true);
        await bridge.SendAskAsync("Друге питання", isNewSession: false);
        await bridge.SendNewChatAsync();
        await bridge.SendAskAsync("Новий чат", isNewSession: true);

        Assert.Equal(new[] { 1, 3, 1 }, messageCounts);
    }

    [Fact]
    public async Task GroqWhisperSttClient_SendsMultipartWavAndParsesText()
    {
        string? capturedContentType = null;
        string? capturedPayloadText = null;
        string? capturedAuth = null;

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedContentType = req.Content!.Headers.ContentType?.MediaType;
            capturedPayloadText = await req.Content.ReadAsStringAsync(ct);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"text":"Поясніть принцип роботи кешу."}""", Encoding.UTF8, "application/json")
            };
        });

        using var httpClient = new HttpClient(handler);
        using var stt = new GroqWhisperSttClient(httpClient);

        var wav = Pcm16WavEncoder.Encode(new float[1600]);
        var settings = new AppSettings
        {
            GroqApiKey = "gsk_unit_test",
            GroqSttModel = "whisper-large-v3-turbo",
            SttLanguage = "uk"
        };

        var text = await stt.TranscribeWavAsync(wav, settings);

        Assert.Equal("Поясніть принцип роботи кешу.", text);
        Assert.Equal("Bearer gsk_unit_test", capturedAuth);
        Assert.Equal("multipart/form-data", capturedContentType);
        Assert.Contains("whisper-large-v3-turbo", capturedPayloadText);
        Assert.Contains("audio.wav", capturedPayloadText);
        Assert.Contains("name=language", capturedPayloadText);
    }

    [Fact]
    public async Task OpenRouterSttClient_SupportsBothDedicatedTranscriptionAndAudioChat()
    {
        var requestedUrls = new List<string>();
        var requestBodies = new List<string>();

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            requestedUrls.Add(req.RequestUri!.ToString());
            requestBodies.Add(await req.Content!.ReadAsStringAsync(ct));

            if (req.RequestUri.ToString().Contains("/audio/transcriptions", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"text":"Dedicated STT текст"}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"Audio Chat STT текст"}}]}""", Encoding.UTF8, "application/json")
            };
        });

        using var httpClient = new HttpClient(handler);
        using var stt = new OpenRouterSttClient(httpClient);
        var wav = Pcm16WavEncoder.Encode(new float[1600]);

        var dedicatedSettings = new AppSettings
        {
            OpenRouterApiKey = "sk-or-stt",
            OpenRouterSttModel = "openai/gpt-4o-mini-transcribe",
            OpenRouterSttUsesTranscriptionEndpoint = true,
            SttLanguage = "uk"
        };
        var dedicatedText = await stt.TranscribeWavAsync(wav, dedicatedSettings);
        Assert.Equal("Dedicated STT текст", dedicatedText);
        Assert.Contains("/api/v1/audio/transcriptions", requestedUrls[0]);
        Assert.Contains("\"input_audio\"", requestBodies[0]);

        var multimodalSettings = new AppSettings
        {
            OpenRouterApiKey = "sk-or-stt",
            OpenRouterSttModel = "google/gemini-2.0-flash-exp:free",
            OpenRouterSttUsesTranscriptionEndpoint = false
        };
        var multimodalText = await stt.TranscribeWavAsync(wav, multimodalSettings);
        Assert.Equal("Audio Chat STT текст", multimodalText);
        Assert.Contains("/api/v1/chat/completions", requestedUrls[1]);
        Assert.Contains("\"input_audio\"", requestBodies[1]);
    }

    [Fact]
    public async Task OpenRouterModelCatalogService_ParsesFreeReasoningAndAudioModels()
    {
        var modelsJson = """
        {
          "data": [
            {
              "id": "deepseek/deepseek-r1-0528:free",
              "name": "DeepSeek R1",
              "context_length": 163840,
              "pricing": { "prompt": "0", "completion": "0" },
              "supported_parameters": ["temperature", "reasoning"],
              "architecture": { "input_modalities": ["text"], "output_modalities": ["text"] }
            },
            {
              "id": "google/gemini-2.0-flash-exp:free",
              "name": "Gemini 2.0 Flash Exp",
              "context_length": 1048576,
              "pricing": { "prompt": "0", "completion": "0" },
              "supported_parameters": ["temperature"],
              "architecture": { "input_modalities": ["text", "audio"], "output_modalities": ["text"] }
            },
            {
              "id": "openai/gpt-4o",
              "name": "GPT-4o",
              "context_length": 128000,
              "pricing": { "prompt": "0.0000025", "completion": "0.00001" },
              "supported_parameters": ["temperature"],
              "architecture": { "input_modalities": ["text"], "output_modalities": ["text"] }
            }
          ]
        }
        """;

        var transcriptionJson = """
        {
          "data": [
            {
              "id": "openai/whisper-large-v3",
              "name": "Whisper Large v3",
              "pricing": { "prompt": "0.000001", "completion": "0" },
              "architecture": { "input_modalities": ["audio"], "output_modalities": ["transcription"] }
            }
          ]
        }
        """;

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("output_modalities=transcription"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(transcriptionJson, Encoding.UTF8, "application/json")
                });
            }

            if (url.Contains("/auth/key"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":{"label":"friend-key","is_free_tier":true}}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(modelsJson, Encoding.UTF8, "application/json")
            });
        });

        using var httpClient = new HttpClient(handler);
        using var catalog = new OpenRouterModelCatalogService(httpClient);

        var snapshot = await catalog.GetCatalogAsync("sk-or-test", forceRefresh: true);
        Assert.False(snapshot.IsFromFallback);

        var r1 = snapshot.LlmModels.Single(m => m.Id == "deepseek/deepseek-r1-0528:free");
        Assert.True(r1.IsFree);
        Assert.True(r1.SupportsReasoning);

        var paid = snapshot.LlmModels.Single(m => m.Id == "openai/gpt-4o");
        Assert.False(paid.IsFree);
        Assert.Equal(2.5m, paid.PromptPricePerMillion);
        Assert.Equal(10m, paid.CompletionPricePerMillion);

        var audioFlash = snapshot.SttModels.Single(m => m.Id == "google/gemini-2.0-flash-exp:free");
        Assert.True(audioFlash.IsFree);
        Assert.True(audioFlash.SupportsAudioInput);
        Assert.False(audioFlash.IsTranscriptionEndpoint);

        var whisper = snapshot.SttModels.Single(m => m.Id == "openai/whisper-large-v3");
        Assert.True(whisper.IsTranscriptionEndpoint);

        var keyCheck = await catalog.TestOpenRouterKeyAsync("sk-or-test");
        Assert.True(keyCheck.IsValid);
        Assert.Contains("Free Tier", keyCheck.Details);
    }

    [Fact]
    public async Task GroqLlmBridge_StreamsUltraFastSse_StripsThinkTags_AndCachesReasoningFallback()
    {
        var bodies = new List<string>();
        int call = 0;

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            call++;
            bodies.Add(await req.Content!.ReadAsStringAsync(ct));

            // 1st call on qwen3-32b simulates HTTP 400 rejecting reasoning_effort
            if (call == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"reasoning_effort rejected"}}""", Encoding.UTF8, "application/json")
                };
            }

            // Stream with inline <think> tag split across SSE chunks
            var sse = string.Join("\n", new[]
            {
                "data: {\"choices\":[{\"delta\":{\"content\":\"<th\"}}]}",
                "data: {\"choices\":[{\"delta\":{\"content\":\"ink>внутрішні роздуми</thi\"}}]}",
                "data: {\"choices\":[{\"delta\":{\"content\":\"nk>По суті, кеш прискорює доступ.\"}}]}",
                "data: [DONE]",
                ""
            });

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });

        using var httpClient = new HttpClient(handler);
        await using var bridge = new GroqLlmBridge(httpClient);
        bridge.Configure("gsk_fast_test", "qwen/qwen3-32b", ReasoningEffortLevel.None);
        await bridge.StartAsync();

        AnswerStreamUpdate? finalUpdate = null;
        bridge.AnswerUpdated += u => { if (u.IsFinal) finalUpdate = u; };

        await bridge.SendAskAsync("Що таке кеш?", isNewSession: true);

        Assert.Equal(2, call); // 1st with reasoning_effort -> 400 -> 2nd without reasoning_effort
        Assert.Contains("\"reasoning_effort\":\"none\"", bodies[0]);
        Assert.DoesNotContain("\"reasoning_effort\"", bodies[1]);
        Assert.NotNull(finalUpdate);
        Assert.Equal("По суті, кеш прискорює доступ.", finalUpdate!.FullText);

        // Next turn uses cached rejection -> fires in 1 single request with 0 retry overhead!
        await bridge.SendAskAsync("А L1 кеш?", isNewSession: false);
        Assert.Equal(3, call);
        Assert.DoesNotContain("\"reasoning_effort\"", bodies[2]);
    }

    [Fact]
    public void ThinkTagStreamFilter_StripsSplitThinkBlocksCleanly()
    {
        var filter = new ThinkTagStreamFilter();
        var sb = new StringBuilder();

        foreach (var part in new[] { "<t", "hink>", "secret ", "reasoning", "</th", "ink>\n  Чиста ", "відповідь." })
        {
            sb.Append(filter.ProcessDelta(part));
        }

        sb.Append(filter.Flush());
        Assert.Equal("Чиста відповідь.", sb.ToString());
        Assert.False(filter.IsInsideThink);
    }

    [Fact]
    public void OpenRouterModelCatalogService_ParsesGroqChatModelsAndFiltersAudioGuardModels()
    {
        var groqJson = """
        {
          "data": [
            { "id": "whisper-large-v3-turbo", "owned_by": "OpenAI", "active": true, "context_window": 448 },
            { "id": "llama-3.3-70b-versatile", "owned_by": "Meta", "active": true, "context_window": 131072 },
            { "id": "llama-3.1-8b-instant", "owned_by": "Meta", "active": true, "context_window": 131072 },
            { "id": "qwen/qwen3-32b", "owned_by": "Alibaba Cloud", "active": true, "context_window": 131072 },
            { "id": "meta-llama/llama-guard-4-12b", "owned_by": "Meta", "active": true, "context_window": 131072 },
            { "id": "inactive-model", "owned_by": "Test", "active": false, "context_window": 8192 }
          ]
        }
        """;

        var models = OpenRouterModelCatalogService.ParseGroqChatModels(groqJson);
        Assert.Equal(3, models.Count);
        Assert.Equal("llama-3.3-70b-versatile", models[0].Id);
        Assert.Equal("llama-3.1-8b-instant", models[1].Id);
        Assert.Equal("qwen/qwen3-32b", models[2].Id);
        Assert.True(models[2].SupportsReasoning);
        Assert.False(models[0].SupportsReasoning);
    }

    [Fact]
    public async Task OpenRouterModelCatalogService_FiltersLlmCatalogToTextInAndTextOnlyOut()
    {
        var requestedUrls = new List<string>();
        var modelsJson = """
        {
          "data": [
            {
              "id": "nvidia/nemotron-3-ultra-550b-a55b:free",
              "name": "Nemotron Ultra",
              "pricing": { "prompt": "0", "completion": "0" },
              "architecture": { "input_modalities": ["text"], "output_modalities": ["text"] }
            },
            {
              "id": "google/gemma-4-31b-it:free",
              "name": "Gemma 4 31B",
              "pricing": { "prompt": "0", "completion": "0" },
              "architecture": { "input_modalities": ["text", "image", "video"], "output_modalities": ["text"] }
            },
            {
              "id": "nvidia/nemotron-3-nano-omni-30b-a3b-reasoning:free",
              "name": "Nemotron Omni",
              "pricing": { "prompt": "0", "completion": "0" },
              "architecture": { "input_modalities": ["text", "audio", "image"], "output_modalities": ["text"] }
            },
            {
              "id": "google/lyria-3-pro-preview",
              "name": "Lyria 3 Pro",
              "pricing": { "prompt": "0", "completion": "0" },
              "architecture": { "input_modalities": ["text", "image"], "output_modalities": ["text", "audio"] }
            },
            {
              "id": "google/gemini-3.1-flash-image",
              "name": "Gemini Image",
              "pricing": { "prompt": "0.0000005", "completion": "0.000003" },
              "architecture": { "input_modalities": ["image", "text"], "output_modalities": ["image", "text"] }
            },
            {
              "id": "vendor/image-only-model:free",
              "name": "Image Only",
              "pricing": { "prompt": "0", "completion": "0" },
              "architecture": { "input_modalities": ["text"], "output_modalities": ["image"] }
            },
            {
              "id": "vendor/video-gen:free",
              "name": "Video Gen",
              "pricing": { "prompt": "0", "completion": "0" },
              "architecture": { "input_modalities": ["text"], "output_modalities": ["text", "video"] }
            },
            {
              "id": "vendor/audio-only-input:free",
              "name": "Audio Only Input",
              "pricing": { "prompt": "0", "completion": "0" },
              "architecture": { "input_modalities": ["audio"], "output_modalities": ["text"] }
            },
            {
              "id": "vendor/embed-model:free",
              "name": "Embeddings",
              "pricing": { "prompt": "0", "completion": "0" },
              "architecture": { "modality": "text->embeddings" }
            },
            {
              "id": "vendor/request-billed-chat",
              "name": "Request Billed",
              "pricing": { "prompt": "0", "completion": "0", "request": "0.01" },
              "architecture": { "input_modalities": ["text"], "output_modalities": ["text"] }
            }
          ]
        }
        """;

        var transcriptionJson = """
        {
          "data": [
            {
              "id": "fish-audio/transcribe-2-pro:free",
              "name": "Fish Audio Transcribe 2 Pro",
              "pricing": { "prompt": "0", "completion": "0" },
              "architecture": { "input_modalities": ["audio"], "output_modalities": ["transcription"] }
            }
          ]
        }
        """;

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            requestedUrls.Add(url);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    url.Contains("output_modalities=transcription") ? transcriptionJson : modelsJson,
                    Encoding.UTF8,
                    "application/json")
            });
        });

        using var httpClient = new HttpClient(handler);
        using var catalog = new OpenRouterModelCatalogService(httpClient);

        var snapshot = await catalog.GetCatalogAsync("sk-or-test", forceRefresh: true);

        Assert.Contains(requestedUrls, u => u.Contains("output_modalities=text", StringComparison.Ordinal));
        Assert.Contains(requestedUrls, u => u.Contains("output_modalities=transcription", StringComparison.Ordinal));

        var llmIds = snapshot.LlmModels.Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains(AppSettings.DefaultOpenRouterLlmModel, llmIds);
        Assert.Contains("nvidia/nemotron-3-ultra-550b-a55b:free", llmIds);
        Assert.Contains("google/gemma-4-31b-it:free", llmIds);
        Assert.Contains("nvidia/nemotron-3-nano-omni-30b-a3b-reasoning:free", llmIds);

        // Non-text output / non-text input models must be excluded from LLM answers catalog
        Assert.DoesNotContain("google/lyria-3-pro-preview", llmIds);
        Assert.DoesNotContain("google/gemini-3.1-flash-image", llmIds);
        Assert.DoesNotContain("vendor/image-only-model:free", llmIds);
        Assert.DoesNotContain("vendor/video-gen:free", llmIds);
        Assert.DoesNotContain("vendor/audio-only-input:free", llmIds);
        Assert.DoesNotContain("vendor/embed-model:free", llmIds);

        // Request-billed model with 0 prompt/completion must not be misclassified as free
        var requestBilled = snapshot.LlmModels.Single(m => m.Id == "vendor/request-billed-chat");
        Assert.False(requestBilled.IsFree);

        // STT catalog keeps free transcription + audio->text models and excludes audio-output models
        var sttIds = snapshot.SttModels.Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("fish-audio/transcribe-2-pro:free", sttIds);
        Assert.Contains("nvidia/nemotron-3-nano-omni-30b-a3b-reasoning:free", sttIds);
        Assert.Contains("vendor/audio-only-input:free", sttIds);
        Assert.DoesNotContain("google/lyria-3-pro-preview", sttIds);
    }

    [Fact]
    public void OpenRouterModelCatalogService_FallbackSnapshotContainsOnlyFreeEligibleModels()
    {
        var fallback = OpenRouterModelCatalogService.CreateFallbackSnapshot();

        Assert.NotEmpty(fallback.LlmModels);
        Assert.NotEmpty(fallback.SttModels);
        Assert.All(fallback.LlmModels, m =>
        {
            Assert.True(m.IsFree);
            Assert.True(OpenRouterModelCatalogService.IsEligibleLlmModel(m));
        });
        Assert.All(fallback.SttModels, m =>
        {
            Assert.True(m.IsFree);
            Assert.True(m.SupportsAudioInput);
        });
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _responder(request, cancellationToken);
    }
}
