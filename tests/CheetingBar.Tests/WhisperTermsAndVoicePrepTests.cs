using System.Net;
using System.Text.Json;
using CheetingBar.Core.Audio;
using CheetingBar.Core.Bridge;
using CheetingBar.Core.Config;
using CheetingBar.Core.Interfaces;
using CheetingBar.Core.Models;
using CheetingBar.Core.Stt;

namespace CheetingBar.Tests;

/// <summary>
/// Offline xUnit tests for feature 007 (whisper-large-v3 default, DPAPI-protected SttCustomTerms,
/// &lt; 16k Groq chat model filtering, and VoicePrepInterviewService multi-turn interview &amp; synthesis).
/// </summary>
public sealed class WhisperTermsAndVoicePrepTests
{
    // ------------------------------------------------------------------
    // 1. Default whisper-large-v3, SttCustomTerms prompt injection & DPAPI
    // ------------------------------------------------------------------

    [Fact]
    public void AppSettings_DefaultGroqSttModelIsWhisperLargeV3_AndCloneCopiesSttCustomTerms()
    {
        Assert.Equal("whisper-large-v3", AppSettings.DefaultGroqSttModel);
        Assert.Equal("whisper-large-v3", GroqWhisperSttClient.AvailableModels[0]);
        Assert.Contains("whisper-large-v3-turbo", GroqWhisperSttClient.AvailableModels);

        var settings = new AppSettings
        {
            SttCustomTerms = "DPAPI, WASAPI, Коваленко"
        };

        Assert.Equal("whisper-large-v3", settings.GroqSttModel);

        var clone = settings.Clone();
        Assert.Equal("DPAPI, WASAPI, Коваленко", clone.SttCustomTerms);

        // Mutating clone must not affect original.
        clone.SttCustomTerms = "changed";
        Assert.Equal("DPAPI, WASAPI, Коваленко", settings.SttCustomTerms);
    }

    [Fact]
    public void GroqWhisperSttClient_ParseCustomTerms_SplitsTrimsDedupesCapsAndSupportsCyrillic()
    {
        Assert.Empty(GroqWhisperSttClient.ParseCustomTerms(null));
        Assert.Empty(GroqWhisperSttClient.ParseCustomTerms("   , ; \r\n "));

        var parsed = GroqWhisperSttClient.ParseCustomTerms(
            "  DPAPI , wasapi; WASAPI\r\nКоваленко\nKubernetes,  gRPC  ;  dpapi  ");

        Assert.Equal(
            new[] { "DPAPI", "wasapi", "Коваленко", "Kubernetes", "gRPC" },
            parsed);

        // Long term (> 40 chars) is truncated to 40 chars; total count capped at 20.
        var manyTerms = string.Join(", ", Enumerable.Range(1, 30).Select(i => $"Term{i:00}")) +
                        ", " + new string('X', 60);
        var capped = GroqWhisperSttClient.ParseCustomTerms(manyTerms);
        Assert.Equal(20, capped.Count);
        Assert.Equal("Term01", capped[0]);
        Assert.Equal("Term20", capped[19]);

        var longOnly = GroqWhisperSttClient.ParseCustomTerms(new string('A', 65));
        Assert.Single(longOnly);
        Assert.Equal(40, longOnly[0].Length);
    }

    [Fact]
    public void GroqWhisperSttClient_BuildWhisperPrompt_PrioritizesCustomTermsOverAutoExtracted()
    {
        var settings = new AppSettings
        {
            SttCustomTerms = "Шевченко, Raft, eBPF",
            SessionContext = "Захист лабораторної з PostgreSQL, Kubernetes та GraphQL",
            PrepExpectedQuestions = "Поясни ACID та MVCC у PostgreSQL"
        };

        var prompt = GroqWhisperSttClient.BuildWhisperPrompt("uk", settings);

        Assert.True(prompt.Length <= 420, $"Prompt exceeded 420 chars: {prompt.Length}");
        Assert.Contains("Шевченко", prompt);
        Assert.Contains("Raft", prompt);
        Assert.Contains("eBPF", prompt);
        Assert.Contains("PostgreSQL", prompt);

        // Custom terms must appear before auto-extracted context terms.
        int customIdx = prompt.IndexOf("Шевченко", StringComparison.Ordinal);
        int autoIdx = prompt.IndexOf("PostgreSQL", StringComparison.Ordinal);
        Assert.True(customIdx >= 0 && autoIdx > customIdx,
            $"Expected custom term before auto term. Prompt: {prompt}");
    }

    [Fact]
    public async Task GroqWhisperSttClient_TranscribeWavAsync_SendsWhisperLargeV3AndCustomTerms()
    {
        string? capturedPayload = null;
        using var http = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedPayload = await req.Content!.ReadAsStringAsync(ct);
            return TestHttp.Json("""{"text":"Пояснюю eBPF та Raft"}""");
        }));
        using var stt = new GroqWhisperSttClient(http);

        var settings = new AppSettings
        {
            GroqApiKey = "gsk_test",
            SttLanguage = "uk",
            SttCustomTerms = "eBPF, Raft, Коваленко"
        };

        var result = await stt.TranscribeWavAsync(Pcm16WavEncoder.Encode(new float[160]), settings);

        Assert.Equal("Пояснюю eBPF та Raft", result);
        Assert.NotNull(capturedPayload);
        Assert.Contains("whisper-large-v3", capturedPayload);
        Assert.DoesNotContain("whisper-large-v3-turbo", capturedPayload);
        Assert.Contains("eBPF", capturedPayload);
        Assert.Contains("Raft", capturedPayload);
        Assert.Contains("Коваленко", capturedPayload);
    }

    [Fact]
    public async Task OpenRouterSttClient_AudioChatEndpoint_InjectsSttCustomTermsIntoPrompt()
    {
        string? capturedBody = null;
        using var http = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return TestHttp.Json("""{"choices":[{"message":{"content":"Використовую WASAPI та DPAPI"}}]}""");
        }));
        using var stt = new OpenRouterSttClient(http);

        var settings = new AppSettings
        {
            OpenRouterApiKey = "sk-or-test",
            OpenRouterSttModel = "google/gemini-2.0-flash-001",
            SttLanguage = "uk",
            SttCustomTerms = "WASAPI, DPAPI, Білоус"
        };

        var transcript = await stt.TranscribeWavAsync(Pcm16WavEncoder.Encode(new float[160]), settings);

        Assert.Equal("Використовую WASAPI та DPAPI", transcript);
        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody);
        var promptText = doc.RootElement
            .GetProperty("messages")[0]
            .GetProperty("content")[0]
            .GetProperty("text")
            .GetString();
        Assert.NotNull(promptText);
        Assert.Contains("Important domain terms/names to spell accurately: WASAPI, DPAPI, Білоус.", promptText);
    }

    [Fact]
    public void SettingsStore_EncryptsSttCustomTermsWithDpapiAtRest_AndRoundTrips()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"cheetingbar-007-dpapi-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string path = Path.Combine(tempDir, "settings.json");

        try
        {
            var store = new SettingsStore(path);
            const string terms = "DPAPI, WASAPI, Коваленко, Kubernetes";

            store.Save(new AppSettings
            {
                GroqApiKey = "gsk_secret",
                SttCustomTerms = terms
            });

            string rawJson = File.ReadAllText(path);
            Assert.DoesNotContain(terms, rawJson);
            Assert.DoesNotContain("Коваленко", rawJson);

            using var doc = JsonDocument.Parse(rawJson);
            string? persistedTerms = doc.RootElement.GetProperty("sttCustomTerms").GetString();
            Assert.NotNull(persistedTerms);
            Assert.StartsWith(WindowsSecretProtector.EncryptedPrefix, persistedTerms);

            var loaded = store.Load();
            Assert.Equal(terms, loaded.SttCustomTerms);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SettingsStore_MigratesLegacyPlaintextSttCustomTermsToDpapiOnLoad()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"cheetingbar-007-migrate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string path = Path.Combine(tempDir, "settings.json");

        try
        {
            const string legacyTerms = "Raft, Paxos, Шевченко";
            File.WriteAllText(path, $$"""
                {
                  "groqVisionModel": "meta-llama/llama-4-scout-17b-16e-instruct",
                  "sttCustomTerms": "{{legacyTerms}}"
                }
                """);

            var store = new SettingsStore(path);
            var loaded = store.Load();

            Assert.Equal(legacyTerms, loaded.SttCustomTerms);

            string migratedJson = File.ReadAllText(path);
            Assert.DoesNotContain(legacyTerms, migratedJson);
            using var doc = JsonDocument.Parse(migratedJson);
            Assert.StartsWith(
                WindowsSecretProtector.EncryptedPrefix,
                doc.RootElement.GetProperty("sttCustomTerms").GetString());
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // ------------------------------------------------------------------
    // 2. < 16k Groq chat model filtering in OpenRouterModelCatalogService
    // ------------------------------------------------------------------

    [Fact]
    public void Catalog_ParseGroqChatModels_FiltersOutContextWindowBelow16k_Keeps16kAndUnknown()
    {
        Assert.Equal(16_000, OpenRouterModelCatalogService.MinGroqChatContextWindow);

        string json = """
        {
          "data": [
            { "id": "tiny-1", "owned_by": "Test", "context_window": 1 },
            { "id": "small-4k", "owned_by": "Test", "context_window": 4096 },
            { "id": "small-8k", "owned_by": "Test", "context_window": 8192 },
            { "id": "just-under-16k", "owned_by": "Test", "context_window": 15999 },
            { "id": "exact-16k", "owned_by": "Test", "context_window": 16000 },
            { "id": "large-128k", "owned_by": "Meta", "context_window": 131072 },
            { "id": "unknown-zero", "owned_by": "Test", "context_window": 0 },
            { "id": "unknown-missing", "owned_by": "Test" }
          ]
        }
        """;

        var models = OpenRouterModelCatalogService.ParseGroqChatModels(json);
        var ids = models.Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.DoesNotContain("tiny-1", ids);
        Assert.DoesNotContain("small-4k", ids);
        Assert.DoesNotContain("small-8k", ids);
        Assert.DoesNotContain("just-under-16k", ids);

        Assert.Contains("exact-16k", ids);
        Assert.Contains("large-128k", ids);
        Assert.Contains("unknown-zero", ids);
        Assert.Contains("unknown-missing", ids);
    }

    [Fact]
    public async Task Catalog_TestGroqKeyAsync_MentionsWhisperLargeV3InReadyMessage()
    {
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Json("""{"data":[{"id":"llama-3.3-70b-versatile","context_window":131072},{"id":"whisper-large-v3"}]}"""))));
        using var catalog = new OpenRouterModelCatalogService(http);

        var result = await catalog.TestGroqKeyAsync("gsk_valid");

        Assert.True(result.IsValid);
        var combined = $"{result.Summary} {result.Details}";
        Assert.Contains("whisper-large-v3", combined);
        Assert.DoesNotContain("whisper-large-v3-turbo", combined);
    }

    // ------------------------------------------------------------------
    // 3. VoicePrepInterviewService: STT routing, multi-turn & synthesis
    // ------------------------------------------------------------------

    [Fact]
    public async Task VoicePrep_TranscribeVoiceAsync_RoutesBySttProvider_FiltersHallucinations_AndSkipsShortWav()
    {
        var groqStt = new StubCloudSttClient((_, _) => Task.FromResult("  Захищаю лабораторну по Docker  "));
        var orStt = new StubCloudSttClient((_, _) => Task.FromResult("Дякую за перегляд!"));
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("HTTP should not be called during STT stub test")));
        using var service = new VoicePrepInterviewService(groqStt, orStt, http);

        var validWav = Pcm16WavEncoder.Encode(new float[320]);

        // Short WAV <= 44 bytes returns empty without hitting STT.
        Assert.Equal(string.Empty, await service.TranscribeVoiceAsync(new byte[44], new AppSettings()));
        Assert.Equal(0, groqStt.CallCount);
        Assert.Equal(0, orStt.CallCount);

        // Groq routing trims transcript.
        var groqResult = await service.TranscribeVoiceAsync(
            validWav,
            new AppSettings { SttProvider = SttProvider.Groq });
        Assert.Equal("Захищаю лабораторну по Docker", groqResult);
        Assert.Equal(1, groqStt.CallCount);
        Assert.Equal(0, orStt.CallCount);

        // OpenRouter routing filters known Whisper hallucination.
        var orResult = await service.TranscribeVoiceAsync(
            validWav,
            new AppSettings { SttProvider = SttProvider.OpenRouter });
        Assert.Equal(string.Empty, orResult);
        Assert.Equal(1, orStt.CallCount);
    }

    [Fact]
    public async Task VoicePrep_AdvanceInterviewAsync_RunsMultiTurnFollowUps_AndForcesSynthesisAtMaxQuestions()
    {
        int callIndex = 0;
        var capturedBodies = new List<string>();

        using var http = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
        {
            Assert.Equal(GroqLlmBridge.ChatCompletionsEndpoint, req.RequestUri!.ToString());
            string body = await req.Content!.ReadAsStringAsync(ct);
            capturedBodies.Add(body);
            callIndex++;

            string assistantContent = callIndex switch
            {
                1 => """{"status":"question","question":"Які підступні питання зазвичай ставить викладач?"}""",
                2 => """<think>Let me ask about teacher preferences.</think>{"status":"question","question":"Який стиль відповідей любить викладач?"}""",
                3 => """
                     ```json
                     {"status":"question","question":"Чи є складні терміни або прізвища для Whisper?"}
                     ```
                     """,
                4 => """
                     <think>Now synthesizing all 4 fields.</think>
                     ```json
                     {
                       "status": "complete",
                       "sessionContext": "Захист лабораторної з Kubernetes та Docker",
                       "prepExpectedQuestions": "Різниця між Pod і Deployment; Liveness vs Readiness probes",
                       "prepTeacherPreferences": "Коротко, чітко, з практичними прикладами",
                       "sttCustomTerms": "Kubernetes, kubelet, etcd, Коваленко"
                     }
                     ```
                     """,
                _ => throw new InvalidOperationException($"Unexpected call #{callIndex}")
            };

            return TestHttp.Json(WrapChatReply(assistantContent));
        }));

        using var service = new VoicePrepInterviewService(httpClient: http);
        var settings = new AppSettings
        {
            Provider = LlmProvider.Groq,
            GroqApiKey = "gsk_test",
            SttLanguage = "uk"
        };

        var history = new List<VoicePrepTurn>
        {
            new("user", "У мене завтра захист лаби по Kubernetes і Docker")
        };

        // Turn 1 -> Q1/3
        var step1 = await service.AdvanceInterviewAsync(history, settings);
        Assert.False(step1.IsComplete);
        Assert.Equal(1, step1.QuestionNumber);
        Assert.Equal(VoicePrepInterviewService.MaxFollowUpQuestions, step1.MaxQuestions);
        Assert.Equal("Які підступні питання зазвичай ставить викладач?", step1.NextQuestion);
        Assert.Null(step1.Synthesis);
        history.Add(new VoicePrepTurn("assistant", step1.NextQuestion!));
        history.Add(new VoicePrepTurn("user", "Часто питає про Pod vs Deployment та probes"));

        // Turn 2 -> Q2/3 (strips <think>)
        var step2 = await service.AdvanceInterviewAsync(history, settings);
        Assert.False(step2.IsComplete);
        Assert.Equal(2, step2.QuestionNumber);
        Assert.Equal("Який стиль відповідей любить викладач?", step2.NextQuestion);
        history.Add(new VoicePrepTurn("assistant", step2.NextQuestion!));
        history.Add(new VoicePrepTurn("user", "Любить коротко і з прикладами"));

        // Turn 3 -> Q3/3 (strips markdown fence)
        var step3 = await service.AdvanceInterviewAsync(history, settings);
        Assert.False(step3.IsComplete);
        Assert.Equal(3, step3.QuestionNumber);
        Assert.Equal("Чи є складні терміни або прізвища для Whisper?", step3.NextQuestion);
        history.Add(new VoicePrepTurn("assistant", step3.NextQuestion!));
        history.Add(new VoicePrepTurn("user", "kubelet, etcd і викладач Коваленко"));

        // Turn 4 -> assistantCount == 3 -> automatically forces synthesis!
        var step4 = await service.AdvanceInterviewAsync(history, settings);
        Assert.True(step4.IsComplete);
        Assert.Null(step4.NextQuestion);
        Assert.Equal(3, step4.QuestionNumber);
        Assert.NotNull(step4.Synthesis);
        Assert.Equal("Захист лабораторної з Kubernetes та Docker", step4.Synthesis!.SessionContext);
        Assert.Equal("Різниця між Pod і Deployment; Liveness vs Readiness probes", step4.Synthesis.PrepExpectedQuestions);
        Assert.Equal("Коротко, чітко, з практичними прикладами", step4.Synthesis.PrepTeacherPreferences);
        Assert.Equal("Kubernetes, kubelet, etcd, Коваленко", step4.Synthesis.SttCustomTerms);

        Assert.Equal(4, callIndex);
        Assert.Contains("\"stream\":false", capturedBodies[0]);
    }

    [Fact]
    public async Task VoicePrep_ForceSynthesizeAsync_SupportsOpenRouterAndArrayFields()
    {
        Uri? capturedUri = null;
        string? capturedBody = null;

        using var http = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedUri = req.RequestUri;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);

            string reply = """
            {
              "status": "complete",
              "sessionContext": "Distributed Systems oral exam",
              "prepExpectedQuestions": ["Explain Raft leader election", "CAP theorem trade-offs"],
              "prepTeacherPreferences": "Precise definitions first",
              "sttCustomTerms": ["Raft", "Paxos", "Linearizability"]
            }
            """;

            return TestHttp.Json(WrapChatReply(reply));
        }));

        using var service = new VoicePrepInterviewService(httpClient: http);
        var settings = new AppSettings
        {
            Provider = LlmProvider.OpenRouter,
            OpenRouterApiKey = "sk-or-test",
            OpenRouterLlmModel = "meta-llama/llama-3.3-70b-instruct:free",
            SttLanguage = "en"
        };

        var history = new[]
        {
            new VoicePrepTurn("user", "Oral exam on Distributed Systems covering Raft and Paxos")
        };

        var synthesis = await service.ForceSynthesizeAsync(history, settings);

        Assert.Equal(OpenRouterLlmBridge.ChatCompletionsEndpoint, capturedUri?.ToString());
        Assert.NotNull(capturedBody);
        Assert.Contains("\"sort\":\"latency\"", capturedBody);
        Assert.Contains("Output ONLY valid JSON", capturedBody);

        Assert.Equal("Distributed Systems oral exam", synthesis.SessionContext);
        Assert.Contains("Explain Raft leader election", synthesis.PrepExpectedQuestions);
        Assert.Contains("CAP theorem trade-offs", synthesis.PrepExpectedQuestions);
        Assert.Equal("Precise definitions first", synthesis.PrepTeacherPreferences);
        Assert.Equal("Raft, Paxos, Linearizability", synthesis.SttCustomTerms);
    }

    [Fact]
    public void VoicePrep_ParseStepAndSynthesis_HandlesMalformedEmptyAndPlainTextFallbacks()
    {
        var history = new[]
        {
            new VoicePrepTurn("user", "Іспит з криптографії, RSA та AES"),
            new VoicePrepTurn("assistant", "Які терміни?"),
            new VoicePrepTurn("user", "Diffie-Hellman, SHA-256")
        };

        // Implicit complete when synthesis fields are present without explicit status.
        var implicitComplete = VoicePrepInterviewService.ParseStepResponse(
            """{"sessionContext":"Криптографія","sttCustomTerms":"RSA, AES"}""",
            assistantCount: 1,
            history);
        Assert.True(implicitComplete.IsComplete);
        Assert.Equal("Криптографія", implicitComplete.Synthesis!.SessionContext);
        Assert.Equal("RSA, AES", implicitComplete.Synthesis.SttCustomTerms);

        // Plain-text non-JSON reply becomes a follow-up question.
        var plainQuestion = VoicePrepInterviewService.ParseStepResponse(
            "Який формат іспиту: усний чи з кодом?",
            assistantCount: 0,
            history);
        Assert.False(plainQuestion.IsComplete);
        Assert.Equal("Який формат іспиту: усний чи з кодом?", plainQuestion.NextQuestion);
        Assert.Equal(1, plainQuestion.QuestionNumber);

        // Empty reply falls back to user turns synthesis.
        var emptyStep = VoicePrepInterviewService.ParseStepResponse("   ", assistantCount: 1, history);
        Assert.True(emptyStep.IsComplete);
        Assert.Contains("Іспит з криптографії, RSA та AES", emptyStep.Synthesis!.SessionContext);
        Assert.Contains("Diffie-Hellman, SHA-256", emptyStep.Synthesis.SessionContext);

        // Malformed JSON in ForceSynthesize falls back to cleaned text as SessionContext.
        var malformedSynthesis = VoicePrepInterviewService.ParseSynthesisResponse(
            "Криптографія: RSA, AES, Diffie-Hellman",
            history);
        Assert.Equal("Криптографія: RSA, AES, Diffie-Hellman", malformedSynthesis.SessionContext);

        // Empty synthesis falls back to user turns from history.
        var emptySynthesis = VoicePrepInterviewService.ParseSynthesisResponse("", history);
        Assert.Contains("Іспит з криптографії", emptySynthesis.SessionContext);
        Assert.DoesNotContain("Які терміни?", emptySynthesis.SessionContext);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "401")]
    [InlineData(HttpStatusCode.TooManyRequests, "429")]
    [InlineData(HttpStatusCode.PaymentRequired, "402")]
    [InlineData(HttpStatusCode.InternalServerError, "500")]
    public async Task VoicePrep_MapsHttpErrorsToFriendlyMessages_AndValidatesApiKeyAndDispose(
        HttpStatusCode status,
        string expectedCode)
    {
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Json("""{"error":{"message":"boom"}}""", status))));
        using var service = new VoicePrepInterviewService(httpClient: http);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ForceSynthesizeAsync(
                new[] { new VoicePrepTurn("user", "Test") },
                new AppSettings { Provider = LlmProvider.Groq, GroqApiKey = "gsk_test" }));
        Assert.Contains(expectedCode, ex.Message);

        // Missing API key throws friendly error before HTTP call.
        var missingKeyEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.AdvanceInterviewAsync(
                new[] { new VoicePrepTurn("user", "Test") },
                new AppSettings { Provider = LlmProvider.Groq, GroqApiKey = "" }));
        Assert.Contains("Groq API Key", missingKeyEx.Message);

        // Disposed service throws ObjectDisposedException.
        service.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            service.TranscribeVoiceAsync(new byte[100], new AppSettings()));
    }

    [Fact]
    public async Task VoicePrep_OpenRouterUses4096MaxTokens_AndRetriesWithoutReasoningOn400()
    {
        var capturedBodies = new List<string>();
        int callCount = 0;

        using var http = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
        {
            string body = await req.Content!.ReadAsStringAsync(ct);
            capturedBodies.Add(body);
            callCount++;

            if (callCount == 1)
            {
                return TestHttp.Json("""{"error":{"message":"reasoning parameter not supported"}}""", HttpStatusCode.BadRequest);
            }

            string reply = """{"status":"complete","sessionContext":"C++ oral exam","prepExpectedQuestions":"Pointers","prepTeacherPreferences":"Concise","sttCustomTerms":"assert, cast"}""";
            return TestHttp.Json(WrapChatReply(reply));
        }));

        using var service = new VoicePrepInterviewService(httpClient: http);
        var settings = new AppSettings
        {
            Provider = LlmProvider.OpenRouter,
            OpenRouterApiKey = "sk-or-test",
            OpenRouterLlmModel = "z-ai/glm-5.3-flash",
            OpenRouterReasoningEffort = ReasoningEffortLevel.Low,
            SttLanguage = "uk"
        };

        var synthesis = await service.ForceSynthesizeAsync(
            new[] { new VoicePrepTurn("user", "Усний іспит з C++") },
            settings);

        Assert.Equal(2, callCount);
        Assert.Contains($"\"max_tokens\":{VoicePrepInterviewService.DefaultMaxOutputTokens}", capturedBodies[0]);
        Assert.Contains("\"reasoning\":{\"effort\":\"low\",\"exclude\":true}", capturedBodies[0]);
        Assert.DoesNotContain("\"reasoning\"", capturedBodies[1]);
        Assert.Contains($"\"max_tokens\":{VoicePrepInterviewService.DefaultMaxOutputTokens}", capturedBodies[1]);
        Assert.Equal("C++ oral exam", synthesis.SessionContext);
        Assert.Equal("Pointers", synthesis.PrepExpectedQuestions);
        Assert.Equal("Concise", synthesis.PrepTeacherPreferences);
        Assert.Equal("assert, cast", synthesis.SttCustomTerms);
    }

    [Fact]
    public void VoicePrep_RecoversCompletedFieldsFromTruncatedJsonInsteadOfDumpingRawJson()
    {
        const string truncatedReply =
            """{"status":"complete","sessionContext":"Усний іспит з C++ (процедурне програмування).","prepExpectedQuestions":"1) передача параметрів; 2) вказівники; 3) повернення посилань (T&).","prepTeacher""";

        var history = new[]
        {
            new VoicePrepTurn("user", "Іспит з C++")
        };

        var step = VoicePrepInterviewService.ParseStepResponse(truncatedReply, assistantCount: 2, history);
        Assert.True(step.IsComplete);
        Assert.Null(step.NextQuestion);
        Assert.NotNull(step.Synthesis);
        Assert.Equal("Усний іспит з C++ (процедурне програмування).", step.Synthesis!.SessionContext);
        Assert.Equal("1) передача параметрів; 2) вказівники; 3) повернення посилань (T&).", step.Synthesis.PrepExpectedQuestions);
        Assert.Equal(string.Empty, step.Synthesis.PrepTeacherPreferences);
        Assert.Equal(string.Empty, step.Synthesis.SttCustomTerms);

        var synthesis = VoicePrepInterviewService.ParseSynthesisResponse(truncatedReply, history);
        Assert.Equal("Усний іспит з C++ (процедурне програмування).", synthesis.SessionContext);
        Assert.Equal("1) передача параметрів; 2) вказівники; 3) повернення посилань (T&).", synthesis.PrepExpectedQuestions);
    }

    [Fact]
    public void SettingsStore_IgnoresRemovedOpenRouterFreeModelsOnlyFieldGracefully()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"cheetingbar-legacy-free-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tempPath, """
            {
              "provider": "OpenRouter",
              "openRouterLlmModel": "z-ai/glm-5.3-flash",
              "openRouterFreeModelsOnly": true,
              "sttLanguage": "uk"
            }
            """);

            var store = new SettingsStore(tempPath);
            var loaded = store.Load();

            Assert.Equal(LlmProvider.OpenRouter, loaded.Provider);
            Assert.Equal("z-ai/glm-5.3-flash", loaded.OpenRouterLlmModel);
            Assert.Equal("uk", loaded.SttLanguage);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    private static string WrapChatReply(string content) =>
        JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    message = new
                    {
                        role = "assistant",
                        content
                    }
                }
            }
        });

    private sealed class StubCloudSttClient : ICloudSttClient
    {
        private readonly Func<byte[], AppSettings, Task<string>> _handler;
        private int _callCount;

        public StubCloudSttClient(Func<byte[], AppSettings, Task<string>> handler, SttProvider provider = SttProvider.Groq)
        {
            _handler = handler;
            Provider = provider;
        }

        public SttProvider Provider { get; }

        public int CallCount => Volatile.Read(ref _callCount);

        public Task<string> TranscribeWavAsync(byte[] wavBytes, AppSettings settings, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _callCount);
            return _handler(wavBytes, settings);
        }
    }
}
