using System.Net;
using System.Text.Json;
using CheetingBar.Core.Audio;
using CheetingBar.Core.Bridge;
using CheetingBar.Core.Models;
using CheetingBar.Core.Stt;

namespace CheetingBar.Tests;

/// <summary>
/// Adversarial tests for the cloud STT clients and the model-catalog service,
/// driven through a stub HTTP handler (no real network access).
/// </summary>
public sealed class AdversarialSttAndCatalogTests
{
    // ------------------------------------------------------------------
    // GroqWhisperSttClient
    // ------------------------------------------------------------------

    [Fact]
    public async Task GroqWhisperSttClient_ShortWavReturnsEmptyWithoutHttpCall()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("HTTP must not be called"));
        using var http = new HttpClient(handler);
        using var stt = new GroqWhisperSttClient(http);

        Assert.Equal(string.Empty, await stt.TranscribeWavAsync(new byte[44], new AppSettings { GroqApiKey = "k" }));
        Assert.Equal(string.Empty, await stt.TranscribeWavAsync(Array.Empty<byte>(), new AppSettings { GroqApiKey = "k" }));
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task GroqWhisperSttClient_ValidatesArgumentsAndApiKey()
    {
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Json("""{"text":"x"}"""))));
        using var stt = new GroqWhisperSttClient(http);
        var wav = Pcm16WavEncoder.Encode(new float[100]);

        await Assert.ThrowsAsync<ArgumentNullException>(() => stt.TranscribeWavAsync(null!, new AppSettings()));
        await Assert.ThrowsAsync<ArgumentNullException>(() => stt.TranscribeWavAsync(wav, null!));
        await Assert.ThrowsAsync<InvalidOperationException>(() => stt.TranscribeWavAsync(wav, new AppSettings()));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "недійсний")]
    [InlineData(HttpStatusCode.Forbidden, "недійсний")]
    [InlineData(HttpStatusCode.TooManyRequests, "ліміт")]
    [InlineData(HttpStatusCode.NotFound, "не знайдена")]
    [InlineData(HttpStatusCode.InternalServerError, "500")]
    public async Task GroqWhisperSttClient_MapsErrorsToFriendlyMessages(HttpStatusCode status, string fragment)
    {
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) => Task.FromResult(
            TestHttp.Json("""{"error":{"message":"server detail"}}""", status))));
        using var stt = new GroqWhisperSttClient(http);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => stt.TranscribeWavAsync(Pcm16WavEncoder.Encode(new float[100]),
                new AppSettings { GroqApiKey = "gsk_key" }));

        Assert.Contains(fragment, ex.Message, StringComparison.OrdinalIgnoreCase);
        if (status == HttpStatusCode.InternalServerError)
        {
            Assert.Contains("server detail", ex.Message);
        }
    }

    [Fact]
    public async Task GroqWhisperSttClient_SendsExpectedMultipartFields()
    {
        string? payload = null;
        using var http = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
        {
            payload = await req.Content!.ReadAsStringAsync(ct);
            return TestHttp.Json("""{"text":"ok"}""");
        }));
        using var stt = new GroqWhisperSttClient(http);

        await stt.TranscribeWavAsync(
            Pcm16WavEncoder.Encode(new float[100]),
            new AppSettings { GroqApiKey = "gsk_key", GroqSttModel = "", SttLanguage = " UK " });

        Assert.NotNull(payload);
        Assert.Contains(AppSettings.DefaultGroqSttModel, payload);
        Assert.Contains("name=language", payload);
        Assert.Contains("uk", payload);
        Assert.Contains("name=response_format", payload);
        Assert.Contains("verbose_json", payload);
        Assert.Contains("name=temperature", payload);
        Assert.Contains("name=prompt", payload);
    }

    [Theory]
    [InlineData("", "uk")]
    [InlineData("auto", "uk")]
    [InlineData("es", "uk")]
    [InlineData("ru", "uk")]
    [InlineData("en", "en")]
    [InlineData("EN-US", "en")]
    public async Task GroqWhisperSttClient_RestrictsLanguageToUkOrEn(string configured, string expected)
    {
        string? payload = null;
        using var http = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
        {
            payload = await req.Content!.ReadAsStringAsync(ct);
            return TestHttp.Json("""{"text":"ok"}""");
        }));
        using var stt = new GroqWhisperSttClient(http);

        await stt.TranscribeWavAsync(
            Pcm16WavEncoder.Encode(new float[100]),
            new AppSettings { GroqApiKey = "gsk_key", SttLanguage = configured });

        Assert.NotNull(payload);
        Assert.Contains("name=language", payload);
        Assert.Contains($"\r\n\r\n{expected}\r\n", payload);
        Assert.Contains("name=prompt", payload);
    }

    [Fact]
    public async Task GroqWhisperSttClient_FiltersVerboseJsonNoiseSegmentsAndPromptEchoes()
    {
        const string verboseJson = """
        {
          "task": "transcribe",
          "language": "Ukrainian",
          "text": "Gracias Поясніть що таке REST API.",
          "segments": [
            {
              "id": 0,
              "text": " Gracias.",
              "avg_logprob": -0.95,
              "compression_ratio": 1.0,
              "no_speech_prob": 0.88
            },
            {
              "id": 1,
              "text": " Розмова українською мовою з англійськими словами, термінами та абревіатурами: API, HTTP, SQL, REST, JSON, TCP, UDP, Git, Docker, CI/CD.",
              "avg_logprob": -0.2,
              "compression_ratio": 1.1,
              "no_speech_prob": 0.05
            },
            {
              "id": 2,
              "text": " Поясніть що таке REST API.",
              "avg_logprob": -0.22,
              "compression_ratio": 1.1,
              "no_speech_prob": 0.04
            },
            {
              "id": 3,
              "text": " так так так так так так так так так так",
              "avg_logprob": -0.40,
              "compression_ratio": 3.1,
              "no_speech_prob": 0.10
            }
          ]
        }
        """;

        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Json(verboseJson))));
        using var stt = new GroqWhisperSttClient(http);

        string result = await stt.TranscribeWavAsync(
            Pcm16WavEncoder.Encode(new float[100]),
            new AppSettings { GroqApiKey = "gsk_key", SessionContext = "Захист лаби з PostgreSQL, OAuth2 та JWT" });

        Assert.Equal("Поясніть що таке REST API.", result);
    }

    [Fact]
    public void GroqWhisperSttClient_BuildWhisperPromptIncludesDomainLatinTerms()
    {
        var prompt = GroqWhisperSttClient.BuildWhisperPrompt("uk", new AppSettings
        {
            SessionContext = "Захист лабораторної з PostgreSQL, OAuth2, JWT та GraphQL"
        });

        Assert.Contains("PostgreSQL", prompt);
        Assert.Contains("OAuth2", prompt);
        Assert.Contains("JWT", prompt);
        Assert.Contains("GraphQL", prompt);
        Assert.True(prompt.Length <= 245);
    }

    [Theory]
    [InlineData("  plain text answer  ", "plain text answer")]
    [InlineData("{\"text\":\"  json answer  \"}", "json answer")]
    [InlineData("{\"text\":\"\"}", "")]
    [InlineData("", "")]
    [InlineData("{oops", "{oops")]
    public async Task GroqWhisperSttClient_ParsesResponseBodies(string body, string expected)
    {
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Json(body))));
        using var stt = new GroqWhisperSttClient(http);

        string result = await stt.TranscribeWavAsync(
            Pcm16WavEncoder.Encode(new float[100]),
            new AppSettings { GroqApiKey = "gsk_key" });

        Assert.Equal(expected, result);
    }

    [Fact]
    public async Task GroqWhisperSttClient_RespectsCancellation()
    {
        using var http = new HttpClient(new StubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return TestHttp.Json("{}");
        }));
        using var stt = new GroqWhisperSttClient(http);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stt.TranscribeWavAsync(
            Pcm16WavEncoder.Encode(new float[100]),
            new AppSettings { GroqApiKey = "gsk_key" },
            cts.Token));
    }

    // ------------------------------------------------------------------
    // OpenRouterSttClient
    // ------------------------------------------------------------------

    [Fact]
    public async Task OpenRouterSttClient_ShortWavReturnsEmptyWithoutHttpOrKey()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("HTTP must not be called"));
        using var http = new HttpClient(handler);
        using var stt = new OpenRouterSttClient(http);

        Assert.Equal(string.Empty, await stt.TranscribeWavAsync(new byte[10], new AppSettings()));
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task OpenRouterSttClient_RequiresApiKey()
    {
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Json("{}"))));
        using var stt = new OpenRouterSttClient(http);

        await Assert.ThrowsAsync<InvalidOperationException>(() => stt.TranscribeWavAsync(
            Pcm16WavEncoder.Encode(new float[100]),
            new AppSettings()));
    }

    [Fact]
    public async Task OpenRouterSttClient_DedicatedEndpointSendsBase64WavAndLanguage()
    {
        string? body = null;
        string? url = null;
        var wav = Pcm16WavEncoder.Encode(new float[100]);

        using var http = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
        {
            url = req.RequestUri!.ToString();
            body = await req.Content!.ReadAsStringAsync(ct);
            return TestHttp.Json("""{"text":"dedicated result"}""");
        }));
        using var stt = new OpenRouterSttClient(http);

        string text = await stt.TranscribeWavAsync(wav, new AppSettings
        {
            OpenRouterApiKey = "sk-or",
            OpenRouterSttModel = "openai/gpt-4o-mini-transcribe",
            OpenRouterSttUsesTranscriptionEndpoint = true,
            SttLanguage = "UK"
        });

        Assert.Equal("dedicated result", text);
        Assert.Contains("/audio/transcriptions", url);
        using var doc = JsonDocument.Parse(body!);
        var root = doc.RootElement;
        Assert.Equal(Convert.ToBase64String(wav), root.GetProperty("input_audio").GetProperty("data").GetString());
        Assert.Equal("wav", root.GetProperty("input_audio").GetProperty("format").GetString());
        Assert.Equal("uk", root.GetProperty("language").GetString());
    }

    [Fact]
    public async Task OpenRouterSttClient_AudioChatEndpointSendsPromptAndExtractsArrayContent()
    {
        string? body = null;
        var wav = Pcm16WavEncoder.Encode(new float[100]);

        using var http = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
        {
            body = await req.Content!.ReadAsStringAsync(ct);
            return TestHttp.Json(
                """{"choices":[{"message":{"content":[{"type":"text","text":"part1 "},{"type":"text","text":"part2"}]}}]}""");
        }));
        using var stt = new OpenRouterSttClient(http);

        string text = await stt.TranscribeWavAsync(wav, new AppSettings
        {
            OpenRouterApiKey = "sk-or",
            OpenRouterSttModel = "google/gemini-2.0-flash-exp:free",
            OpenRouterSttUsesTranscriptionEndpoint = false,
            SttLanguage = "uk"
        });

        Assert.Equal("part1 part2", text);
        using var doc = JsonDocument.Parse(body!);
        var content = doc.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.Contains("Primary language hint: uk", content[0].GetProperty("text").GetString());
        Assert.Equal(
            Convert.ToBase64String(wav),
            content[1].GetProperty("input_audio").GetProperty("data").GetString());
    }

    [Theory]
    [InlineData("{\"choices\":[{\"message\":{\"content\":null}}]}", "")]
    [InlineData("{\"choices\":[]}", "")]
    [InlineData("{}", "")]
    [InlineData("not json", "")]
    [InlineData("{\"choices\":[{\"message\":{\"content\":\"  direct  \"}}]}", "direct")]
    public async Task OpenRouterSttClient_MalformedChatResponsesDegradeToEmpty(
        string responseBody, string expected)
    {
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Json(responseBody))));
        using var stt = new OpenRouterSttClient(http);

        string text = await stt.TranscribeWavAsync(
            Pcm16WavEncoder.Encode(new float[100]),
            new AppSettings { OpenRouterApiKey = "sk-or" });

        Assert.Equal(expected, text);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "недійсний")]
    [InlineData(HttpStatusCode.PaymentRequired, "платна")]
    [InlineData(HttpStatusCode.TooManyRequests, "Ліміт")]
    [InlineData(HttpStatusCode.InternalServerError, "server detail")]
    public async Task OpenRouterSttClient_MapsErrorsToFriendlyMessages(
        HttpStatusCode status, string fragment)
    {
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) => Task.FromResult(
            TestHttp.Json("""{"error":{"message":"server detail"}}""", status))));
        using var stt = new OpenRouterSttClient(http);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => stt.TranscribeWavAsync(
            Pcm16WavEncoder.Encode(new float[100]),
            new AppSettings { OpenRouterApiKey = "sk-or" }));

        Assert.Contains(fragment, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------
    // OpenRouterModelCatalogService
    // ------------------------------------------------------------------

    [Fact]
    public async Task Catalog_FallsBackWhenEveryRequestFails()
    {
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Json("{}", HttpStatusCode.InternalServerError))));
        using var catalog = new OpenRouterModelCatalogService(http);

        var snapshot = await catalog.GetCatalogAsync("sk-or", forceRefresh: true);

        Assert.True(snapshot.IsFromFallback);
        Assert.Contains(snapshot.LlmModels, m => m.Id == AppSettings.DefaultOpenRouterLlmModel);
        Assert.NotEmpty(snapshot.SttModels);
    }

    [Fact]
    public async Task Catalog_CachesSuccessfulSnapshotUntilForced()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Json("""{"data":[]}""")));
        using var http = new HttpClient(handler);
        using var catalog = new OpenRouterModelCatalogService(http);

        var first = await catalog.GetCatalogAsync(forceRefresh: true);
        var second = await catalog.GetCatalogAsync();
        int afterCache = handler.CallCount;
        var third = await catalog.GetCatalogAsync(forceRefresh: true);

        Assert.False(first.IsFromFallback);
        Assert.Same(first, second);
        Assert.Equal(2, afterCache);
        Assert.Equal(4, handler.CallCount);
        Assert.NotSame(first, third);
    }

    [Fact]
    public async Task Catalog_DoesNotServeCachedFallbackForLong()
    {
        int calls = 0;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            int n = Interlocked.Increment(ref calls);
            return n <= 2
                ? Task.FromResult(TestHttp.Json("{}", HttpStatusCode.BadGateway))
                : Task.FromResult(TestHttp.Json("""{"data":[]}"""));
        });

        using var http = new HttpClient(handler);
        using var catalog = new OpenRouterModelCatalogService(http);

        var fallback = await catalog.GetCatalogAsync(forceRefresh: true);
        var retried = await catalog.GetCatalogAsync();

        Assert.True(fallback.IsFromFallback);
        Assert.False(retried.IsFromFallback);
    }

    [Fact]
    public async Task Catalog_ParseFailureFallsBackInsteadOfThrowing()
    {
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Json("""{"data":[null,5,"text"]}"""))));
        using var catalog = new OpenRouterModelCatalogService(http);

        var snapshot = await catalog.GetCatalogAsync(forceRefresh: true);

        Assert.True(snapshot.IsFromFallback);
    }

    [Fact]
    public async Task Catalog_CancellationPropagates()
    {
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Json("""{"data":[]}"""))));
        using var catalog = new OpenRouterModelCatalogService(http);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => catalog.GetCatalogAsync(ct: cts.Token));
    }

    [Fact]
    public async Task Catalog_ConcurrentCallsShareOneFetch()
    {
        var handler = new StubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(25, ct);
            return TestHttp.Json("""{"data":[]}""");
        });
        using var http = new HttpClient(handler);
        using var catalog = new OpenRouterModelCatalogService(http);

        var results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => catalog.GetCatalogAsync()));

        Assert.Equal(2, handler.CallCount); // main catalog + transcription catalog, fetched once
        Assert.All(results, r => Assert.Same(results[0], r));
    }

    [Fact]
    public async Task Catalog_ClampsNegativePricesAsFreeAndScalesPerMillion()
    {
        string modelsJson = """
        {
          "data": [
            { "id": "neg/model", "name": "Neg", "pricing": { "prompt": "-5", "completion": "-1" } },
            { "id": "paid/model", "name": "Paid", "pricing": { "prompt": "0.000001", "completion": "0.000002" } }
          ]
        }
        """;

        var handler = new StubHttpMessageHandler((req, _) => Task.FromResult(
            req.RequestUri!.ToString().Contains("output_modalities=transcription")
                ? TestHttp.Json("""{"data":[]}""")
                : TestHttp.Json(modelsJson)));

        using var http = new HttpClient(handler);
        using var catalog = new OpenRouterModelCatalogService(http);

        var snapshot = await catalog.GetCatalogAsync(forceRefresh: true);

        var neg = snapshot.LlmModels.Single(m => m.Id == "neg/model");
        var paid = snapshot.LlmModels.Single(m => m.Id == "paid/model");
        Assert.True(neg.IsFree); // negative price is clamped to 0 and therefore treated as free
        Assert.False(paid.IsFree);
        Assert.Equal(1m, paid.PromptPricePerMillion);
        Assert.Equal(2m, paid.CompletionPricePerMillion);
    }

    [Fact]
    public void Catalog_ParseGroqChatModelsFiltersNonChatAndOrdersByPreference()
    {
        string json = """
        {
          "data": [
            { "id": "zzz-model", "owned_by": "Z", "context_window": 32768 },
            { "id": "tiny-context-8k", "owned_by": "Meta", "context_window": 8192 },
            { "id": "qwen/qwen3-32b", "owned_by": "Alibaba Cloud", "context_window": 131072 },
            { "id": "openai/gpt-oss-120b", "owned_by": "OpenAI", "context_window": 131072 },
            { "id": "llama-3.1-8b-instant", "owned_by": "Meta", "context_window": 131072 },
            { "id": "llama-3.3-70b-versatile", "owned_by": "Meta", "context_window": 131072 },
            { "id": "aaa-model", "owned_by": "", "context_window": 16000 },
            { "id": "whisper-large-v3", "active": true },
            { "id": "llama-guard-4-12b", "active": true },
            { "id": "tts-1", "active": true },
            { "id": "playai-tts", "active": true },
            { "id": "orpheus-tts", "active": true },
            { "id": "safeguard-20b", "active": true },
            { "id": "inactive-model", "active": false },
            { "id": null },
            { "id": "   " }
          ]
        }
        """;

        var models = OpenRouterModelCatalogService.ParseGroqChatModels(json);

        Assert.Equal(
            new[]
            {
                "llama-3.3-70b-versatile",
                "llama-3.1-8b-instant",
                "openai/gpt-oss-120b",
                "qwen/qwen3-32b",
                "aaa-model",
                "zzz-model"
            },
            models.Select(m => m.Id).ToArray());

        Assert.True(models.Single(m => m.Id == "qwen/qwen3-32b").SupportsReasoning);
        Assert.True(models.Single(m => m.Id == "openai/gpt-oss-120b").SupportsReasoning);
        Assert.False(models.Single(m => m.Id == "llama-3.3-70b-versatile").SupportsReasoning);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{}")]
    [InlineData("{\"data\":\"nope\"}")]
    [InlineData("{\"data\":[]}")]
    public void Catalog_ParseGroqChatModelsHandlesDegenerateInput(string json)
    {
        Assert.Empty(OpenRouterModelCatalogService.ParseGroqChatModels(json));
    }

    [Fact]
    public async Task Catalog_GroqModelsWithoutKeyReturnsFallbackWithoutHttp()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("HTTP must not be called"));
        using var http = new HttpClient(handler);
        using var catalog = new OpenRouterModelCatalogService(http);

        var models = await catalog.GetGroqChatModelsAsync(apiKey: null);

        Assert.Equal(OpenRouterModelCatalogService.CreateFallbackGroqModels().Count, models.Count);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task Catalog_GroqModelsAreCachedAndRefreshed()
    {
        string json = """{"data":[{"id":"llama-3.3-70b-versatile","owned_by":"Meta","context_window":131072}]}""";
        int calls = 0;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(TestHttp.Json(json));
        });

        using var http = new HttpClient(handler);
        using var catalog = new OpenRouterModelCatalogService(http);

        var first = await catalog.GetGroqChatModelsAsync("gsk_key");
        var second = await catalog.GetGroqChatModelsAsync("gsk_key");
        var forced = await catalog.GetGroqChatModelsAsync("gsk_key", forceRefresh: true);

        Assert.Single(first);
        Assert.Same(first, second);
        Assert.Equal(2, calls);
        Assert.Single(forced);
    }

    [Fact]
    public async Task Catalog_GroqModelsFallBackOnHttpErrorOrEmptyParse()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Json("""{"data":[{"id":"whisper-large-v3"}]}""")));
        using var http = new HttpClient(handler);
        using var catalog = new OpenRouterModelCatalogService(http);

        var models = await catalog.GetGroqChatModelsAsync("gsk_key");
        Assert.Equal(OpenRouterModelCatalogService.CreateFallbackGroqModels().Count, models.Count);

        var failing = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Json("{}", HttpStatusCode.InternalServerError)));
        using var http2 = new HttpClient(failing);
        using var catalog2 = new OpenRouterModelCatalogService(http2);
        var fallback = await catalog2.GetGroqChatModelsAsync("gsk_key");
        Assert.Equal(OpenRouterModelCatalogService.CreateFallbackGroqModels().Count, fallback.Count);
    }

    [Fact]
    public async Task Catalog_TestOpenRouterKeyHandlesAllOutcomes()
    {
        // empty key -> no HTTP
        var noHttp = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("HTTP must not be called"));
        using (var http = new HttpClient(noHttp))
        using (var catalog = new OpenRouterModelCatalogService(http))
        {
            var empty = await catalog.TestOpenRouterKeyAsync("   ");
            Assert.False(empty.IsValid);
            Assert.Equal(0, noHttp.CallCount);
        }

        // 401
        using (var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Json("{}", HttpStatusCode.Unauthorized)))))
        using (var catalog = new OpenRouterModelCatalogService(http))
        {
            var result = await catalog.TestOpenRouterKeyAsync("sk-or");
            Assert.False(result.IsValid);
            Assert.Contains("401", result.Summary);
        }

        // 200 with key details
        using (var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Json(
                """{"data":{"label":"friend-key","is_free_tier":true,"limit_remaining":1.25}}""")))))
        using (var catalog = new OpenRouterModelCatalogService(http))
        {
            var result = await catalog.TestOpenRouterKeyAsync("sk-or");
            Assert.True(result.IsValid);
            Assert.Contains("friend-key", result.Details);
            Assert.Contains("Free Tier", result.Details);
        }

        // 200 with garbage body
        using (var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Text("not json")))))
        using (var catalog = new OpenRouterModelCatalogService(http))
        {
            var result = await catalog.TestOpenRouterKeyAsync("sk-or");
            Assert.True(result.IsValid);
            Assert.Contains("Підключення успішне", result.Details);
        }

        // transport failure
        using (var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException("network down"))))
        using (var catalog = new OpenRouterModelCatalogService(http))
        {
            var result = await catalog.TestOpenRouterKeyAsync("sk-or");
            Assert.False(result.IsValid);
            Assert.Contains("Не вдалося підключитися", result.Summary);
        }
    }

    [Fact]
    public async Task Catalog_TestGroqKeyHandlesAllOutcomes()
    {
        var noHttp = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("HTTP must not be called"));
        using (var http = new HttpClient(noHttp))
        using (var catalog = new OpenRouterModelCatalogService(http))
        {
            var empty = await catalog.TestGroqKeyAsync("");
            Assert.False(empty.IsValid);
            Assert.Equal(0, noHttp.CallCount);
        }

        using (var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Json("{}", HttpStatusCode.Unauthorized)))))
        using (var catalog = new OpenRouterModelCatalogService(http))
        {
            var result = await catalog.TestGroqKeyAsync("gsk");
            Assert.False(result.IsValid);
            Assert.Contains("401", result.Summary);
        }

        using (var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Json("""{"data":[{"id":"whisper-large-v3-turbo"}]}""")))))
        using (var catalog = new OpenRouterModelCatalogService(http))
        {
            var result = await catalog.TestGroqKeyAsync("gsk");
            Assert.True(result.IsValid);
            Assert.Contains("Whisper", result.Details);
        }

        using (var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Json("""{"data":[]}""")))))
        using (var catalog = new OpenRouterModelCatalogService(http))
        {
            var result = await catalog.TestGroqKeyAsync("gsk");
            Assert.True(result.IsValid);
            Assert.Contains("Підключення успішне", result.Details);
        }

        using (var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Json("{}", HttpStatusCode.InternalServerError)))))
        using (var catalog = new OpenRouterModelCatalogService(http))
        {
            var result = await catalog.TestGroqKeyAsync("gsk");
            Assert.False(result.IsValid);
            Assert.Contains("500", result.Summary);
        }
    }
}
