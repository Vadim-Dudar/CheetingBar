using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using CheetingBar.Core.Config;
using CheetingBar.Core.Interfaces;
using CheetingBar.Core.Models;

namespace CheetingBar.Core.Bridge;

/// <summary>
/// Fetches and caches live OpenRouter model catalogs (LLM + Audio/STT) and validates
/// OpenRouter and Groq API keys.
/// </summary>
public sealed class OpenRouterModelCatalogService : IOpenRouterModelCatalogService, IDisposable
{
    public const string OpenRouterModelsEndpoint = "https://openrouter.ai/api/v1/models?output_modalities=text";
    public const string OpenRouterTranscriptionModelsEndpoint = "https://openrouter.ai/api/v1/models?output_modalities=transcription";
    public const string OpenRouterAuthKeyEndpoint = "https://openrouter.ai/api/v1/auth/key";
    public const string GroqModelsEndpoint = "https://api.groq.com/openai/v1/models";
    public const int MinGroqChatContextWindow = 16_000;

    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly SemaphoreSlim _cacheLock = new(1, 1);

    private OpenRouterCatalogSnapshot? _cached;
    private IReadOnlyList<GroqModelInfo>? _cachedGroqModels;
    private DateTimeOffset _cachedGroqModelsAt;

    public OpenRouterModelCatalogService(HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = CloudHttpClientFactory.Create(TimeSpan.FromSeconds(20));
            _ownsHttpClient = true;
        }
    }

    public async Task<OpenRouterCatalogSnapshot> GetCatalogAsync(
        string? apiKey = null,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        await _cacheLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh &&
                _cached is not null &&
                !_cached.IsFromFallback &&
                (DateTimeOffset.UtcNow - _cached.FetchedAtUtc) < CacheTtl)
            {
                return _cached;
            }

            try
            {
                var mainTask = FetchModelsJsonAsync(OpenRouterModelsEndpoint, apiKey, ct);
                var sttTask = TryFetchModelsJsonAsync(OpenRouterTranscriptionModelsEndpoint, apiKey, ct);

                await Task.WhenAll((Task)mainTask, (Task)sttTask).ConfigureAwait(false);

                var textModels = ParseModels(mainTask.Result, isFromTranscriptionQuery: false);
                var transcriptionModels = string.IsNullOrWhiteSpace(sttTask.Result)
                    ? []
                    : ParseModels(sttTask.Result!, isFromTranscriptionQuery: true);

                var snapshot = BuildSnapshot(textModels, transcriptionModels, isFromFallback: false);
                _cached = snapshot;
                return snapshot;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                if (_cached is not null)
                {
                    return _cached;
                }

                var fallback = CreateFallbackSnapshot();
                _cached = fallback;
                return fallback;
            }
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    public async Task<IReadOnlyList<GroqModelInfo>> GetGroqChatModelsAsync(
        string? apiKey = null,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return CreateFallbackGroqModels();
        }

        await _cacheLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh &&
                _cachedGroqModels is not null &&
                (DateTimeOffset.UtcNow - _cachedGroqModelsAt) < CacheTtl)
            {
                return _cachedGroqModels;
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, GroqModelsEndpoint);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

                using HttpResponseMessage response = await _httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                    .ConfigureAwait(false);

                response.EnsureSuccessStatusCode();
                string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

                var parsed = ParseGroqChatModels(json);
                if (parsed.Count > 0)
                {
                    _cachedGroqModels = parsed;
                    _cachedGroqModelsAt = DateTimeOffset.UtcNow;
                    return parsed;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Fall back to curated list below.
            }

            return _cachedGroqModels ?? CreateFallbackGroqModels();
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    public static IReadOnlyList<GroqModelInfo> ParseGroqChatModels(string json)
    {
        var result = new List<GroqModelInfo>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return result;
        }

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in data.EnumerateArray())
        {
            if (!item.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var id = idProp.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(id) || IsNonChatGroqModel(id))
            {
                continue;
            }

            if (item.TryGetProperty("active", out var activeProp) && activeProp.ValueKind == JsonValueKind.False)
            {
                continue;
            }

            var ownedBy = item.TryGetProperty("owned_by", out var ownerProp) && ownerProp.ValueKind == JsonValueKind.String
                ? ownerProp.GetString()?.Trim() ?? string.Empty
                : string.Empty;

            int contextWindow = item.TryGetProperty("context_window", out var ctxProp) && ctxProp.ValueKind == JsonValueKind.Number
                ? ctxProp.GetInt32()
                : 0;

            if (contextWindow > 0 && contextWindow < MinGroqChatContextWindow)
            {
                continue;
            }

            result.Add(new GroqModelInfo(
                Id: id,
                OwnedBy: ownedBy,
                ContextWindow: contextWindow,
                SupportsReasoning: GroqLlmBridge.IsKnownReasoningModel(id),
                SupportsVision: GroqLlmBridge.IsKnownVisionModel(id)));
        }

        return result
            .OrderByDescending(m => string.Equals(m.Id, AppSettings.DefaultGroqLlmModel, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(m => string.Equals(m.Id, "llama-3.1-8b-instant", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(m => m.Id.Contains("gpt-oss", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(m => m.Id.Contains("qwen", StringComparison.OrdinalIgnoreCase))
            .ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static IReadOnlyList<GroqModelInfo> CreateFallbackGroqModels() =>
    [
        new("llama-3.3-70b-versatile", "Meta", 131_072, SupportsReasoning: false),
        new("llama-3.1-8b-instant", "Meta", 131_072, SupportsReasoning: false),
        new("openai/gpt-oss-120b", "OpenAI", 131_072, SupportsReasoning: true),
        new("openai/gpt-oss-20b", "OpenAI", 131_072, SupportsReasoning: true),
        new("qwen/qwen3-32b", "Alibaba Cloud", 131_072, SupportsReasoning: true),
        new("meta-llama/llama-4-scout-17b-16e-instruct", "Meta", 131_072, SupportsReasoning: false, SupportsVision: true),
        new("meta-llama/llama-4-maverick-17b-128e-instruct", "Meta", 131_072, SupportsReasoning: false, SupportsVision: true)
    ];

    private static bool IsNonChatGroqModel(string modelId) =>
        modelId.Contains("whisper", StringComparison.OrdinalIgnoreCase) ||
        modelId.Contains("guard", StringComparison.OrdinalIgnoreCase) ||
        modelId.Contains("tts", StringComparison.OrdinalIgnoreCase) ||
        modelId.Contains("playai", StringComparison.OrdinalIgnoreCase) ||
        modelId.Contains("orpheus", StringComparison.OrdinalIgnoreCase) ||
        modelId.Contains("safeguard", StringComparison.OrdinalIgnoreCase);

    public async Task<ApiConnectionCheckResult> TestOpenRouterKeyAsync(
        string apiKey,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new ApiConnectionCheckResult(
                IsValid: false,
                Summary: "Ключ OpenRouter не введений.",
                Details: "Отримай безкоштовний ключ на https://openrouter.ai/keys");
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, OpenRouterAuthKeyEndpoint);
            CloudHttpClientFactory.AddOpenRouterHeaders(request, apiKey);

            using HttpResponseMessage response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                .ConfigureAwait(false);

            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new ApiConnectionCheckResult(
                    IsValid: false,
                    Summary: "Недійсний OpenRouter API Key (401).",
                    Details: "Перевір, чи правильно скопійований ключ `sk-or-v1-...`.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new ApiConnectionCheckResult(
                    IsValid: false,
                    Summary: $"Помилка перевірки OpenRouter ({(int)response.StatusCode}).",
                    Details: body.Length > 160 ? body[..160] : body);
            }

            var details = ParseOpenRouterKeyDetails(body);
            return new ApiConnectionCheckResult(
                IsValid: true,
                Summary: "✓ OpenRouter API Key активний",
                Details: details);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ApiConnectionCheckResult(
                IsValid: false,
                Summary: "Не вдалося підключитися до OpenRouter.",
                Details: ex.Message);
        }
    }

    public async Task<ApiConnectionCheckResult> TestGroqKeyAsync(
        string apiKey,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new ApiConnectionCheckResult(
                IsValid: false,
                Summary: "Ключ Groq не введений.",
                Details: "Отримай безкоштовний ключ на https://console.groq.com/keys");
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, GroqModelsEndpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

            using HttpResponseMessage response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                .ConfigureAwait(false);

            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new ApiConnectionCheckResult(
                    IsValid: false,
                    Summary: "Недійсний Groq API Key (401).",
                    Details: "Перевір ключ `gsk_...` із Groq Console.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new ApiConnectionCheckResult(
                    IsValid: false,
                    Summary: $"Помилка перевірки Groq ({(int)response.StatusCode}).",
                    Details: body.Length > 160 ? body[..160] : body);
            }

            var whisperCount = CountWhisperModels(body);
            var details = whisperCount > 0
                ? $"Знайдено Whisper-моделей: {whisperCount} (whisper-large-v3 готовий)."
                : "Підключення успішне, API відповідає.";

            return new ApiConnectionCheckResult(
                IsValid: true,
                Summary: "✓ Groq API Key активний",
                Details: details);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ApiConnectionCheckResult(
                IsValid: false,
                Summary: "Не вдалося підключитися до Groq API.",
                Details: ex.Message);
        }
    }

    internal static IReadOnlyList<OpenRouterModelInfo> ParseModels(string json, bool isFromTranscriptionQuery)
    {
        var result = new List<OpenRouterModelInfo>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return result;
        }

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in data.EnumerateArray())
        {
            if (!item.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var id = idProp.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            var name = item.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                ? nameProp.GetString()?.Trim() ?? id
                : id;

            int contextLength = item.TryGetProperty("context_length", out var ctxProp) && ctxProp.ValueKind == JsonValueKind.Number
                ? ctxProp.GetInt32()
                : 0;

            decimal promptPricePerToken = 0m;
            decimal completionPricePerToken = 0m;
            decimal requestPrice = 0m;
            decimal imagePrice = 0m;
            decimal audioPrice = 0m;
            bool hasPricing = false;

            if (item.TryGetProperty("pricing", out var pricing) && pricing.ValueKind == JsonValueKind.Object)
            {
                hasPricing = true;
                promptPricePerToken = ParseDecimalField(pricing, "prompt");
                completionPricePerToken = ParseDecimalField(pricing, "completion");
                requestPrice = ParseDecimalField(pricing, "request");
                imagePrice = ParseDecimalField(pricing, "image");
                audioPrice = ParseDecimalField(pricing, "audio");
            }

            bool isFree =
                id.EndsWith(":free", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, "openrouter/free", StringComparison.OrdinalIgnoreCase) ||
                (hasPricing &&
                 promptPricePerToken == 0m &&
                 completionPricePerToken == 0m &&
                 requestPrice == 0m &&
                 imagePrice == 0m &&
                 audioPrice == 0m);

            bool supportsReasoning = false;
            if (item.TryGetProperty("supported_parameters", out var paramsProp) && paramsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in paramsProp.EnumerateArray())
                {
                    if (p.ValueKind == JsonValueKind.String)
                    {
                        var val = p.GetString();
                        if (string.Equals(val, "reasoning", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(val, "include_reasoning", StringComparison.OrdinalIgnoreCase))
                        {
                            supportsReasoning = true;
                            break;
                        }
                    }
                }
            }

            bool hasInputModalities = false;
            bool hasOutputModalities = false;
            bool supportsTextInput = false;
            bool supportsTextOutput = false;
            bool hasNonTextOutputModality = false;
            bool supportsAudioInput = isFromTranscriptionQuery;
            bool supportsVision = false;
            bool isTranscriptionEndpoint = isFromTranscriptionQuery;

            if (item.TryGetProperty("architecture", out var arch) && arch.ValueKind == JsonValueKind.Object)
            {
                if (arch.TryGetProperty("input_modalities", out var inMods) && inMods.ValueKind == JsonValueKind.Array)
                {
                    hasInputModalities = true;
                    foreach (var mod in inMods.EnumerateArray())
                    {
                        if (mod.ValueKind != JsonValueKind.String)
                        {
                            continue;
                        }

                        var modName = mod.GetString()?.Trim();
                        if (string.IsNullOrEmpty(modName))
                        {
                            continue;
                        }

                        if (string.Equals(modName, "text", StringComparison.OrdinalIgnoreCase))
                        {
                            supportsTextInput = true;
                        }
                        else if (string.Equals(modName, "audio", StringComparison.OrdinalIgnoreCase))
                        {
                            supportsAudioInput = true;
                        }
                        else if (string.Equals(modName, "image", StringComparison.OrdinalIgnoreCase))
                        {
                            supportsVision = true;
                        }
                    }
                }

                if (arch.TryGetProperty("output_modalities", out var outMods) && outMods.ValueKind == JsonValueKind.Array)
                {
                    hasOutputModalities = true;
                    foreach (var mod in outMods.EnumerateArray())
                    {
                        if (mod.ValueKind != JsonValueKind.String)
                        {
                            continue;
                        }

                        var modName = mod.GetString()?.Trim();
                        if (string.IsNullOrEmpty(modName))
                        {
                            continue;
                        }

                        if (string.Equals(modName, "text", StringComparison.OrdinalIgnoreCase))
                        {
                            supportsTextOutput = true;
                        }
                        else
                        {
                            hasNonTextOutputModality = true;
                            if (string.Equals(modName, "transcription", StringComparison.OrdinalIgnoreCase))
                            {
                                isTranscriptionEndpoint = true;
                                supportsAudioInput = true;
                            }
                        }
                    }
                }

                if ((!hasInputModalities || !hasOutputModalities) &&
                    arch.TryGetProperty("modality", out var modalityProp) &&
                    modalityProp.ValueKind == JsonValueKind.String)
                {
                    var modality = modalityProp.GetString();
                    var arrowIdx = string.IsNullOrWhiteSpace(modality)
                        ? -1
                        : modality.IndexOf("->", StringComparison.Ordinal);
                    if (arrowIdx > 0)
                    {
                        if (!hasInputModalities)
                        {
                            var inTokens = modality![..arrowIdx].Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                            if (inTokens.Length > 0)
                            {
                                hasInputModalities = true;
                                supportsTextInput = inTokens.Any(t => string.Equals(t, "text", StringComparison.OrdinalIgnoreCase));
                                if (inTokens.Any(t => string.Equals(t, "audio", StringComparison.OrdinalIgnoreCase)))
                                {
                                    supportsAudioInput = true;
                                }
                                if (inTokens.Any(t => string.Equals(t, "image", StringComparison.OrdinalIgnoreCase)))
                                {
                                    supportsVision = true;
                                }
                            }
                        }

                        if (!hasOutputModalities)
                        {
                            var outTokens = modality![(arrowIdx + 2)..].Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                            if (outTokens.Length > 0)
                            {
                                hasOutputModalities = true;
                                supportsTextOutput = outTokens.Any(t => string.Equals(t, "text", StringComparison.OrdinalIgnoreCase));
                                hasNonTextOutputModality = outTokens.Any(t => !string.Equals(t, "text", StringComparison.OrdinalIgnoreCase));
                                if (outTokens.Any(t => string.Equals(t, "transcription", StringComparison.OrdinalIgnoreCase)))
                                {
                                    isTranscriptionEndpoint = true;
                                    supportsAudioInput = true;
                                }
                            }
                        }
                    }
                }
            }

            if (!hasInputModalities && !isFromTranscriptionQuery)
            {
                supportsTextInput = true;
            }

            if (!hasOutputModalities && !isFromTranscriptionQuery)
            {
                supportsTextOutput = true;
            }

            result.Add(new OpenRouterModelInfo(
                Id: id,
                Name: name,
                IsFree: isFree,
                SupportsReasoning: supportsReasoning,
                SupportsAudioInput: supportsAudioInput,
                IsTranscriptionEndpoint: isTranscriptionEndpoint,
                ContextLength: contextLength,
                PromptPricePerMillion: promptPricePerToken * 1_000_000m,
                CompletionPricePerMillion: completionPricePerToken * 1_000_000m,
                SupportsTextInput: supportsTextInput,
                SupportsTextOutput: supportsTextOutput,
                HasNonTextOutputModality: hasNonTextOutputModality,
                SupportsVision: supportsVision));
        }

        return result;
    }

    internal static OpenRouterCatalogSnapshot BuildSnapshot(
        IReadOnlyList<OpenRouterModelInfo> textModels,
        IReadOnlyList<OpenRouterModelInfo> transcriptionModels,
        bool isFromFallback)
    {
        var llmById = new Dictionary<string, OpenRouterModelInfo>(StringComparer.OrdinalIgnoreCase);

        // Always keep openrouter/free at the top as a resilient auto-routed free default.
        llmById[AppSettings.DefaultOpenRouterLlmModel] = new OpenRouterModelInfo(
            Id: AppSettings.DefaultOpenRouterLlmModel,
            Name: "Auto Free Router (автовибір швидкої безкоштовної)",
            IsFree: true,
            SupportsReasoning: true,
            SupportsAudioInput: false,
            IsTranscriptionEndpoint: false);

        foreach (var m in textModels)
        {
            if (!IsEligibleLlmModel(m))
            {
                continue;
            }

            llmById[m.Id] = m;
        }

        var sortedLlm = llmById.Values
            .OrderByDescending(m => string.Equals(m.Id, AppSettings.DefaultOpenRouterLlmModel, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(m => m.IsFree)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var sttById = new Dictionary<string, OpenRouterModelInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in transcriptionModels)
        {
            if (m.SupportsAudioInput)
            {
                sttById[m.Id] = m;
            }
        }

        foreach (var m in textModels)
        {
            if (m.SupportsAudioInput &&
                m.SupportsTextOutput &&
                !m.HasNonTextOutputModality &&
                !sttById.ContainsKey(m.Id))
            {
                sttById[m.Id] = m;
            }
        }

        var sortedStt = sttById.Values
            .OrderByDescending(m => m.IsFree)
            .ThenByDescending(m => m.IsTranscriptionEndpoint)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new OpenRouterCatalogSnapshot(
            LlmModels: sortedLlm,
            SttModels: sortedStt,
            FetchedAtUtc: DateTimeOffset.UtcNow,
            IsFromFallback: isFromFallback);
    }

    public static bool IsEligibleLlmModel(OpenRouterModelInfo model) =>
        !model.IsTranscriptionEndpoint &&
        model.SupportsTextInput &&
        model.SupportsTextOutput &&
        !model.HasNonTextOutputModality;

    public static OpenRouterCatalogSnapshot CreateFallbackSnapshot()
    {
        var fallbackLlm = new List<OpenRouterModelInfo>
        {
            new(AppSettings.DefaultOpenRouterLlmModel, "Auto Free Router (автовибір безкоштовної)", true, true, false, false),
            new("google/gemma-4-31b-it:free", "Google: Gemma 4 31B", true, false, false, false, 262_144, SupportsVision: true),
            new("nvidia/nemotron-3-ultra-550b-a55b:free", "NVIDIA: Nemotron 3 Ultra 550B", true, true, false, false, 262_144),
            new("nvidia/nemotron-3.5-lightning:free", "NVIDIA: Nemotron 3.5 Lightning", true, true, false, false, 262_144),
            new("nvidia/nemotron-3-nano-omni-30b-a3b-reasoning:free", "NVIDIA: Nemotron 3 Nano Omni 30B", true, true, true, false, 262_144, SupportsVision: true)
        };

        var fallbackStt = new List<OpenRouterModelInfo>
        {
            new("fish-audio/transcribe-2-pro:free", "Fish Audio: Transcribe 2 Pro", true, false, true, true),
            new("nvidia/nemotron-3-nano-omni-30b-a3b-reasoning:free", "NVIDIA: Nemotron 3 Nano Omni 30B", true, true, true, false, 262_144)
        };

        return new OpenRouterCatalogSnapshot(
            LlmModels: fallbackLlm,
            SttModels: fallbackStt,
            FetchedAtUtc: DateTimeOffset.UtcNow,
            IsFromFallback: true);
    }

    private async Task<string> FetchModelsJsonAsync(string url, string? apiKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        CloudHttpClientFactory.AddOpenRouterHeaders(request, apiKey);

        using HttpResponseMessage response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
            .ConfigureAwait(false);

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private async Task<string?> TryFetchModelsJsonAsync(string url, string? apiKey, CancellationToken ct)
    {
        try
        {
            return await FetchModelsJsonAsync(url, apiKey, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static decimal ParseDecimalField(JsonElement obj, string fieldName)
    {
        if (!obj.TryGetProperty(fieldName, out var prop))
        {
            return 0m;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out var num))
        {
            return Math.Max(0m, num);
        }

        if (prop.ValueKind == JsonValueKind.String &&
            decimal.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return Math.Max(0m, parsed);
        }

        return 0m;
    }

    private static string ParseOpenRouterKeyDetails(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                var parts = new List<string>();

                if (data.TryGetProperty("label", out var labelProp) &&
                    labelProp.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(labelProp.GetString()))
                {
                    parts.Add($"Ключ: {labelProp.GetString()}");
                }

                if (data.TryGetProperty("is_free_tier", out var freeProp) &&
                    (freeProp.ValueKind == JsonValueKind.True || freeProp.ValueKind == JsonValueKind.False))
                {
                    parts.Add(freeProp.GetBoolean() ? "Тариф: Free Tier" : "Тариф: Paid / Credits");
                }

                if (data.TryGetProperty("limit_remaining", out var remProp) && remProp.ValueKind == JsonValueKind.Number)
                {
                    parts.Add($"Залишок ліміту: ${remProp.GetDouble():0.####}");
                }

                if (parts.Count > 0)
                {
                    return string.Join(" · ", parts);
                }
            }
        }
        catch
        {
            // Fall through to generic success message.
        }

        return "Підключення успішне, каталог моделей доступний.";
    }

    private static int CountWhisperModels(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                return 0;
            }

            int count = 0;
            foreach (var item in data.EnumerateArray())
            {
                if (item.TryGetProperty("id", out var idProp) &&
                    idProp.ValueKind == JsonValueKind.String &&
                    idProp.GetString()?.Contains("whisper", StringComparison.OrdinalIgnoreCase) == true)
                {
                    count++;
                }
            }

            return count;
        }
        catch
        {
            return 0;
        }
    }

    public void Dispose()
    {
        _cacheLock.Dispose();
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
