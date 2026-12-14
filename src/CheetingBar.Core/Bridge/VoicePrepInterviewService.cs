using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CheetingBar.Core.Audio;
using CheetingBar.Core.Config;
using CheetingBar.Core.Interfaces;
using CheetingBar.Core.Models;
using CheetingBar.Core.Stt;

namespace CheetingBar.Core.Bridge;

/// <summary>
/// Orchestrates an interactive voice-driven exam preparation interview:
/// transcribes RAM-only WAV voice answers via the active cloud STT client,
/// runs up to <see cref="MaxFollowUpQuestions"/> targeted follow-up questions
/// via the configured cloud LLM (Groq or OpenRouter), and synthesizes structured
/// exam preparation fields (<c>SessionContext</c>, <c>PrepExpectedQuestions</c>,
/// <c>PrepTeacherPreferences</c>, and <c>SttCustomTerms</c>).
/// </summary>
public sealed class VoicePrepInterviewService : IVoicePrepInterviewService
{
    public const int MaxFollowUpQuestions = 3;
    public const int DefaultMaxOutputTokens = 4096;

    private readonly ICloudSttClient _groqSttClient;
    private readonly ICloudSttClient _openRouterSttClient;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsGroqStt;
    private readonly bool _ownsOpenRouterStt;
    private readonly bool _ownsHttpClient;
    private bool _disposed;

    public VoicePrepInterviewService(
        ICloudSttClient? groqSttClient = null,
        ICloudSttClient? openRouterSttClient = null,
        HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = CloudHttpClientFactory.Create(TimeSpan.FromSeconds(45));
            _ownsHttpClient = true;
        }

        if (groqSttClient is not null)
        {
            _groqSttClient = groqSttClient;
            _ownsGroqStt = false;
        }
        else
        {
            _groqSttClient = new GroqWhisperSttClient(_httpClient);
            _ownsGroqStt = true;
        }

        if (openRouterSttClient is not null)
        {
            _openRouterSttClient = openRouterSttClient;
            _ownsOpenRouterStt = false;
        }
        else
        {
            _openRouterSttClient = new OpenRouterSttClient(_httpClient);
            _ownsOpenRouterStt = true;
        }
    }

    public async Task<string> TranscribeVoiceAsync(
        byte[] wavBytes,
        AppSettings settings,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(wavBytes);
        ArgumentNullException.ThrowIfNull(settings);

        if (wavBytes.Length <= 44)
        {
            return string.Empty;
        }

        var sttClient = settings.SttProvider == SttProvider.OpenRouter
            ? _openRouterSttClient
            : _groqSttClient;

        var raw = await sttClient.TranscribeWavAsync(wavBytes, settings, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw) || WhisperHallucinationFilter.IsLikelyHallucination(raw))
        {
            return string.Empty;
        }

        return raw.Trim();
    }

    public async Task<VoicePrepStepResult> AdvanceInterviewAsync(
        IReadOnlyList<VoicePrepTurn> history,
        AppSettings settings,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(settings);

        int assistantCount = CountAssistantTurns(history);
        if (assistantCount >= MaxFollowUpQuestions)
        {
            var synthesis = await ForceSynthesizeAsync(history, settings, ct).ConfigureAwait(false);
            return new VoicePrepStepResult(
                IsComplete: true,
                NextQuestion: null,
                QuestionNumber: MaxFollowUpQuestions,
                MaxQuestions: MaxFollowUpQuestions,
                Synthesis: synthesis,
                AssistantMessage: null);
        }

        string language = AppSettings.NormalizeSttLanguage(settings.SttLanguage);
        string systemPrompt = BuildInterviewSystemPrompt(language, assistantCount);
        var messages = BuildChatMessages(systemPrompt, history, finalInstruction: null);

        string rawReply = await SendChatCompletionAsync(messages, settings, ct).ConfigureAwait(false);
        string cleaned = StripThinkTags(rawReply);

        return ParseStepResponse(cleaned, assistantCount, history);
    }

    public async Task<VoicePrepSynthesis> ForceSynthesizeAsync(
        IReadOnlyList<VoicePrepTurn> history,
        AppSettings settings,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(settings);

        string language = AppSettings.NormalizeSttLanguage(settings.SttLanguage);
        string systemPrompt = BuildSynthesisSystemPrompt(language);
        string finalInstruction = language == AppSettings.EnglishSttLanguage
            ? "Synthesize all details from the conversation above into the final JSON object now. Output ONLY valid JSON."
            : "Синтезуй усі деталі з розмови вище у фінальний JSON-об'єкт прямо зараз. Поверни ТІЛЬКИ валідний JSON.";

        var messages = BuildChatMessages(systemPrompt, history, finalInstruction);
        string rawReply = await SendChatCompletionAsync(messages, settings, ct).ConfigureAwait(false);
        string cleaned = StripThinkTags(rawReply);

        return ParseSynthesisResponse(cleaned, history);
    }

    internal static VoicePrepStepResult ParseStepResponse(
        string cleanedText,
        int assistantCount,
        IReadOnlyList<VoicePrepTurn> history)
    {
        var jsonCandidate = ExtractJsonObject(cleanedText);
        if (!string.IsNullOrWhiteSpace(jsonCandidate))
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonCandidate);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var root = doc.RootElement;
                    string? status = TryGetStringProperty(root, "status");
                    string? question = TryGetStringProperty(root, "question");

                    bool hasSynthesisFields =
                        HasAnyProperty(root, "sessionContext", "prepExpectedQuestions", "prepTeacherPreferences", "sttCustomTerms");

                    if (string.Equals(status, "complete", StringComparison.OrdinalIgnoreCase) ||
                        (string.IsNullOrWhiteSpace(question) && hasSynthesisFields))
                    {
                        var synthesis = ExtractSynthesisFromElement(root, history);
                        return new VoicePrepStepResult(
                            IsComplete: true,
                            NextQuestion: null,
                            QuestionNumber: assistantCount,
                            MaxQuestions: MaxFollowUpQuestions,
                            Synthesis: synthesis,
                            AssistantMessage: null);
                    }

                    if (!string.IsNullOrWhiteSpace(question))
                    {
                        var trimmedQuestion = question.Trim();
                        return new VoicePrepStepResult(
                            IsComplete: false,
                            NextQuestion: trimmedQuestion,
                            QuestionNumber: Math.Min(assistantCount + 1, MaxFollowUpQuestions),
                            MaxQuestions: MaxFollowUpQuestions,
                            Synthesis: null,
                            AssistantMessage: trimmedQuestion);
                    }
                }
            }
            catch (JsonException)
            {
                // Fall through to truncated-JSON recovery / plain-text fallback below.
            }
        }

        // Defensive recovery: if the LLM response was truncated mid-JSON (e.g. hit an upstream token cap),
        // salvage any complete fields instead of displaying raw broken JSON as a follow-up question.
        if (TryRecoverFromTruncatedJson(cleanedText, history, out var recoveredSynthesis, out var recoveredQuestion))
        {
            if (recoveredSynthesis is not null)
            {
                return new VoicePrepStepResult(
                    IsComplete: true,
                    NextQuestion: null,
                    QuestionNumber: assistantCount,
                    MaxQuestions: MaxFollowUpQuestions,
                    Synthesis: recoveredSynthesis,
                    AssistantMessage: null);
            }

            if (!string.IsNullOrWhiteSpace(recoveredQuestion))
            {
                return new VoicePrepStepResult(
                    IsComplete: false,
                    NextQuestion: recoveredQuestion,
                    QuestionNumber: Math.Min(assistantCount + 1, MaxFollowUpQuestions),
                    MaxQuestions: MaxFollowUpQuestions,
                    Synthesis: null,
                    AssistantMessage: recoveredQuestion);
            }
        }

        var fallbackQuestion = cleanedText.Trim();
        if (string.IsNullOrWhiteSpace(fallbackQuestion))
        {
            var fallbackSynthesis = BuildFallbackSynthesis(history);
            return new VoicePrepStepResult(
                IsComplete: true,
                NextQuestion: null,
                QuestionNumber: assistantCount,
                MaxQuestions: MaxFollowUpQuestions,
                Synthesis: fallbackSynthesis,
                AssistantMessage: null);
        }

        return new VoicePrepStepResult(
            IsComplete: false,
            NextQuestion: fallbackQuestion,
            QuestionNumber: Math.Min(assistantCount + 1, MaxFollowUpQuestions),
            MaxQuestions: MaxFollowUpQuestions,
            Synthesis: null,
            AssistantMessage: fallbackQuestion);
    }

    internal static VoicePrepSynthesis ParseSynthesisResponse(
        string cleanedText,
        IReadOnlyList<VoicePrepTurn> history)
    {
        var jsonCandidate = ExtractJsonObject(cleanedText);
        if (!string.IsNullOrWhiteSpace(jsonCandidate))
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonCandidate);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    return ExtractSynthesisFromElement(doc.RootElement, history);
                }
            }
            catch (JsonException)
            {
                // Fall through to truncated-JSON recovery / graceful fallback.
            }
        }

        if (TryRecoverFromTruncatedJson(cleanedText, history, out var recoveredSynthesis, out _) &&
            recoveredSynthesis is not null)
        {
            return recoveredSynthesis;
        }

        if (!string.IsNullOrWhiteSpace(cleanedText))
        {
            return new VoicePrepSynthesis(
                SessionContext: cleanedText.Trim(),
                PrepExpectedQuestions: string.Empty,
                PrepTeacherPreferences: string.Empty,
                SttCustomTerms: string.Empty);
        }

        return BuildFallbackSynthesis(history);
    }

    internal static string? ExtractJsonObject(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var working = text.Trim();

        // Strip leading/trailing markdown code fences if present.
        if (working.StartsWith("```", StringComparison.Ordinal))
        {
            int firstNewline = working.IndexOf('\n');
            if (firstNewline >= 0)
            {
                working = working[(firstNewline + 1)..];
            }

            int lastFence = working.LastIndexOf("```", StringComparison.Ordinal);
            if (lastFence >= 0)
            {
                working = working[..lastFence];
            }

            working = working.Trim();
        }

        int start = working.IndexOf('{');
        int end = working.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return null;
        }

        return working[start..(end + 1)];
    }

    internal static bool TryRecoverFromTruncatedJson(
        string? text,
        IReadOnlyList<VoicePrepTurn> history,
        out VoicePrepSynthesis? synthesis,
        out string? question)
    {
        synthesis = null;
        question = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var working = text.Trim();
        if (working.StartsWith("```", StringComparison.Ordinal))
        {
            int firstNewline = working.IndexOf('\n');
            if (firstNewline >= 0)
            {
                working = working[(firstNewline + 1)..];
            }

            int lastFence = working.LastIndexOf("```", StringComparison.Ordinal);
            if (lastFence >= 0)
            {
                working = working[..lastFence];
            }

            working = working.Trim();
        }

        int objStart = working.IndexOf('{');
        if (objStart < 0)
        {
            return false;
        }

        string slice = working[objStart..];
        string? sessionContext = TryExtractJsonStringField(slice, "sessionContext")?.Trim();
        string? expectedQuestions = TryExtractJsonStringField(slice, "prepExpectedQuestions")?.Trim();
        string? teacherPrefs = TryExtractJsonStringField(slice, "prepTeacherPreferences")?.Trim();
        string? sttTerms = TryExtractJsonStringField(slice, "sttCustomTerms")?.Trim();

        if (!string.IsNullOrEmpty(sessionContext) ||
            !string.IsNullOrEmpty(expectedQuestions) ||
            !string.IsNullOrEmpty(teacherPrefs) ||
            !string.IsNullOrEmpty(sttTerms))
        {
            synthesis = new VoicePrepSynthesis(
                SessionContext: sessionContext ?? string.Empty,
                PrepExpectedQuestions: expectedQuestions ?? string.Empty,
                PrepTeacherPreferences: teacherPrefs ?? string.Empty,
                SttCustomTerms: sttTerms ?? string.Empty);
            return true;
        }

        string? recoveredQ = TryExtractJsonStringField(slice, "question")?.Trim();
        if (!string.IsNullOrEmpty(recoveredQ))
        {
            question = recoveredQ;
            return true;
        }

        return false;
    }

    private static string? TryExtractJsonStringField(string jsonFragment, string fieldName)
    {
        string needle = $"\"{fieldName}\"";
        int keyIdx = jsonFragment.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        if (keyIdx < 0)
        {
            return null;
        }

        int i = keyIdx + needle.Length;
        while (i < jsonFragment.Length && char.IsWhiteSpace(jsonFragment[i]))
        {
            i++;
        }

        if (i >= jsonFragment.Length || jsonFragment[i] != ':')
        {
            return null;
        }

        i++;
        while (i < jsonFragment.Length && char.IsWhiteSpace(jsonFragment[i]))
        {
            i++;
        }

        if (i >= jsonFragment.Length || jsonFragment[i] != '"')
        {
            return null;
        }

        int quoteStart = i;
        i++;
        bool escaped = false;
        while (i < jsonFragment.Length)
        {
            char c = jsonFragment[i];
            if (escaped)
            {
                escaped = false;
            }
            else if (c == '\\')
            {
                escaped = true;
            }
            else if (c == '"')
            {
                string rawJsonString = jsonFragment[quoteStart..(i + 1)];
                try
                {
                    return JsonSerializer.Deserialize<string>(rawJsonString);
                }
                catch (JsonException)
                {
                    return null;
                }
            }

            i++;
        }

        return null;
    }

    internal static string StripThinkTags(string? rawText)
    {
        if (string.IsNullOrEmpty(rawText))
        {
            return string.Empty;
        }

        var filter = new ThinkTagStreamFilter();
        return (filter.ProcessDelta(rawText) + filter.Flush()).Trim();
    }

    private async Task<string> SendChatCompletionAsync(
        IReadOnlyList<Dictionary<string, string>> messages,
        AppSettings settings,
        CancellationToken ct)
    {
        bool useOpenRouter = settings.Provider == LlmProvider.OpenRouter;

        if (useOpenRouter)
        {
            var apiKey = settings.OpenRouterApiKey?.Trim();
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                throw new InvalidOperationException("Не вказано OpenRouter API Key. Додай його в Налаштуваннях або перемкни провайдера на Groq.");
            }

            string model = string.IsNullOrWhiteSpace(settings.OpenRouterLlmModel)
                ? AppSettings.DefaultOpenRouterLlmModel
                : settings.OpenRouterLlmModel.Trim();

            bool includeReasoning = settings.OpenRouterReasoningEffort != ReasoningEffortLevel.Auto;

            var (statusCode, body) = await SendOpenRouterCompletionRequestAsync(
                    apiKey,
                    model,
                    settings.OpenRouterReasoningEffort,
                    includeReasoning,
                    messages,
                    ct)
                .ConfigureAwait(false);

            // If the upstream provider rejects the reasoning parameter with HTTP 400,
            // seamlessly retry once without it (matching OpenRouterLlmBridge).
            if (includeReasoning && statusCode == HttpStatusCode.BadRequest)
            {
                (statusCode, body) = await SendOpenRouterCompletionRequestAsync(
                        apiKey,
                        model,
                        ReasoningEffortLevel.Auto,
                        includeReasoning: false,
                        messages,
                        ct)
                    .ConfigureAwait(false);
            }

            if ((int)statusCode < 200 || (int)statusCode >= 300)
            {
                throw CreateFriendlyLlmException(statusCode, body, model, isOpenRouter: true);
            }

            return ExtractChatContent(body);
        }
        else
        {
            var apiKey = settings.GroqApiKey?.Trim();
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                throw new InvalidOperationException("Не вказано Groq API Key. Додай його в Налаштуваннях або перемкни провайдера на OpenRouter.");
            }

            string model = string.IsNullOrWhiteSpace(settings.GroqLlmModel)
                ? AppSettings.DefaultGroqLlmModel
                : settings.GroqLlmModel.Trim();

            var payload = new Dictionary<string, object?>
            {
                ["model"] = model,
                ["stream"] = false,
                ["temperature"] = 0.3,
                ["max_completion_tokens"] = DefaultMaxOutputTokens,
                ["messages"] = messages
            };

            string jsonPayload = JsonSerializer.Serialize(payload);
            using var request = new HttpRequestMessage(HttpMethod.Post, GroqLlmBridge.ChatCompletionsEndpoint)
            {
                Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            using HttpResponseMessage response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                .ConfigureAwait(false);

            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw CreateFriendlyLlmException(response.StatusCode, body, model, isOpenRouter: false);
            }

            return ExtractChatContent(body);
        }
    }

    private async Task<(HttpStatusCode StatusCode, string Body)> SendOpenRouterCompletionRequestAsync(
        string apiKey,
        string model,
        ReasoningEffortLevel reasoningEffort,
        bool includeReasoning,
        IReadOnlyList<Dictionary<string, string>> messages,
        CancellationToken ct)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["stream"] = false,
            ["temperature"] = 0.3,
            ["max_tokens"] = DefaultMaxOutputTokens,
            ["provider"] = new Dictionary<string, object>
            {
                ["sort"] = "latency",
                ["allow_fallbacks"] = true
            },
            ["messages"] = messages
        };

        if (includeReasoning && reasoningEffort != ReasoningEffortLevel.Auto)
        {
            string effortValue = reasoningEffort switch
            {
                ReasoningEffortLevel.None => "none",
                ReasoningEffortLevel.Low => "low",
                ReasoningEffortLevel.Medium => "medium",
                ReasoningEffortLevel.High => "high",
                _ => "low"
            };

            payload["reasoning"] = new Dictionary<string, object>
            {
                ["effort"] = effortValue,
                ["exclude"] = true
            };
        }

        string jsonPayload = JsonSerializer.Serialize(payload);
        using var request = new HttpRequestMessage(HttpMethod.Post, OpenRouterLlmBridge.ChatCompletionsEndpoint)
        {
            Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
        };
        CloudHttpClientFactory.AddOpenRouterHeaders(request, apiKey);

        using HttpResponseMessage response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
            .ConfigureAwait(false);

        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return (response.StatusCode, body);
    }

    private static string ExtractChatContent(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return string.Empty;
        }

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
        {
            return string.Empty;
        }

        var first = choices[0];
        if (!first.TryGetProperty("message", out var message) ||
            !message.TryGetProperty("content", out var content))
        {
            return string.Empty;
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString() ?? string.Empty;
        }

        if (content.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var part in content.EnumerateArray())
            {
                if (part.TryGetProperty("text", out var textPart) &&
                    textPart.ValueKind == JsonValueKind.String)
                {
                    sb.Append(textPart.GetString());
                }
            }

            return sb.ToString();
        }

        return string.Empty;
    }

    private static List<Dictionary<string, string>> BuildChatMessages(
        string systemPrompt,
        IReadOnlyList<VoicePrepTurn> history,
        string? finalInstruction)
    {
        var messages = new List<Dictionary<string, string>>(history.Count + 2)
        {
            new() { ["role"] = "system", ["content"] = systemPrompt }
        };

        foreach (var turn in history)
        {
            if (string.IsNullOrWhiteSpace(turn.Text))
            {
                continue;
            }

            var role = string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                ? "assistant"
                : "user";

            messages.Add(new Dictionary<string, string>
            {
                ["role"] = role,
                ["content"] = turn.Text.Trim()
            });
        }

        if (!string.IsNullOrWhiteSpace(finalInstruction))
        {
            messages.Add(new Dictionary<string, string>
            {
                ["role"] = "user",
                ["content"] = finalInstruction
            });
        }

        return messages;
    }

    private static string BuildInterviewSystemPrompt(string language, int assistantCount)
    {
        int remaining = Math.Max(0, MaxFollowUpQuestions - assistantCount);
        if (language == AppSettings.EnglishSttLanguage)
        {
            return
                "You are an exam preparation interviewer helping a student quickly configure their AI teleprompter before an oral exam, lab defense, or technical interview. " +
                $"You may ask at most {remaining} more short, high-value follow-up question(s) (1 question per turn) to gather missing details across four areas: " +
                "(1) subject/topic/tech stack/project summary (sessionContext), " +
                "(2) expected or tricky questions/tasks (prepExpectedQuestions), " +
                "(3) teacher/interviewer style, preferred phrasing, or strict requirements (prepTeacherPreferences), " +
                "(4) hard-to-transcribe domain terms, acronyms, names, libraries, or formulas for Whisper STT (sttCustomTerms, comma-separated). " +
                "If key information is still missing and remaining > 0, respond ONLY with valid JSON: " +
                "{\"status\":\"question\",\"question\":\"<one concise follow-up question>\"}. " +
                "If you already have enough detail to fill the fields well, respond ONLY with valid JSON: " +
                "{\"status\":\"complete\",\"sessionContext\":\"...\",\"prepExpectedQuestions\":\"...\",\"prepTeacherPreferences\":\"...\",\"sttCustomTerms\":\"term1, term2, ...\"}. " +
                "Do not wrap JSON in markdown fences and do not add any extra text.";
        }

        return
            "Ти — асистент-інтерв'юер для швидкої підготовки студента до усного іспиту, захисту лабораторної або технічної співбесіди. " +
            $"Тобі залишилось щонайбільше {remaining} коротких уточнюючих запитань (по 1 запитанню за хід), щоб зібрати відсутні деталі за 4 напрямками: " +
            "(1) предмет, тема, стек технологій або суть проєкту (sessionContext), " +
            "(2) очікувані чи підступні запитання/завдання (prepExpectedQuestions), " +
            "(3) стиль викладача/інтерв'юера, вимоги до формулювань (prepTeacherPreferences), " +
            "(4) складні терміни, абревіатури, власні назви, бібліотеки чи формули для точнішого розпізнавання Whisper STT (sttCustomTerms, через кому). " +
            "Якщо важливих деталей ще бракує і ліміт запитань не вичерпано, поверни ТІЛЬКИ валідний JSON українською: " +
            "{\"status\":\"question\",\"question\":\"<одне коротке уточнююче запитання>\"}. " +
            "Якщо деталей уже достатньо, поверни ТІЛЬКИ валідний JSON: " +
            "{\"status\":\"complete\",\"sessionContext\":\"...\",\"prepExpectedQuestions\":\"...\",\"prepTeacherPreferences\":\"...\",\"sttCustomTerms\":\"term1, term2, ...\"}. " +
            "Не додавай markdown-блоків і жодного зайвого тексту поза JSON.";
    }

    private static string BuildSynthesisSystemPrompt(string language)
    {
        if (language == AppSettings.EnglishSttLanguage)
        {
            return
                "You synthesize a student's voice interview into concise, structured exam preparation settings. " +
                "Return ONLY valid JSON with these exact string fields: " +
                "{\"status\":\"complete\",\"sessionContext\":\"...\",\"prepExpectedQuestions\":\"...\",\"prepTeacherPreferences\":\"...\",\"sttCustomTerms\":\"term1, term2, ...\"}. " +
                "Keep each field concise, factual, and directly based on the interview. " +
                "Put domain-specific terms, acronyms, library names, and tricky vocabulary as a comma-separated list in sttCustomTerms. " +
                "Use empty strings for fields with no information. Output JSON only without markdown fences.";
        }

        return
            "Ти структуруєш голосове інтерв'ю студента в стислі налаштування підготовки до здачі. " +
            "Поверни ТІЛЬКИ валідний JSON із точними рядковими полями українською (зберігаючи англійські техтерміни в оригіналі): " +
            "{\"status\":\"complete\",\"sessionContext\":\"...\",\"prepExpectedQuestions\":\"...\",\"prepTeacherPreferences\":\"...\",\"sttCustomTerms\":\"term1, term2, ...\"}. " +
            "Кожне поле має бути лаконічним і без води. У sttCustomTerms перелічи через кому специфічні терміни, абревіатури, назви технологій чи прізвища для Whisper. " +
            "Якщо для поля немає даних — залиш порожній рядок. Поверни ТІЛЬКИ JSON без markdown-блоків.";
    }

    private static VoicePrepSynthesis ExtractSynthesisFromElement(
        JsonElement root,
        IReadOnlyList<VoicePrepTurn> history)
    {
        var sessionContext = TryGetStringProperty(root, "sessionContext")?.Trim() ?? string.Empty;
        var expectedQuestions = TryGetStringProperty(root, "prepExpectedQuestions")?.Trim() ?? string.Empty;
        var teacherPrefs = TryGetStringProperty(root, "prepTeacherPreferences")?.Trim() ?? string.Empty;
        var sttTerms = TryGetStringProperty(root, "sttCustomTerms")?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(sessionContext) &&
            string.IsNullOrEmpty(expectedQuestions) &&
            string.IsNullOrEmpty(teacherPrefs) &&
            string.IsNullOrEmpty(sttTerms))
        {
            return BuildFallbackSynthesis(history);
        }

        return new VoicePrepSynthesis(
            SessionContext: sessionContext,
            PrepExpectedQuestions: expectedQuestions,
            PrepTeacherPreferences: teacherPrefs,
            SttCustomTerms: sttTerms);
    }

    private static VoicePrepSynthesis BuildFallbackSynthesis(IReadOnlyList<VoicePrepTurn> history)
    {
        var userText = string.Join(
            Environment.NewLine,
            history
                .Where(t => !string.Equals(t.Role, "assistant", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(t.Text))
                .Select(t => t.Text.Trim()));

        return new VoicePrepSynthesis(
            SessionContext: userText,
            PrepExpectedQuestions: string.Empty,
            PrepTeacherPreferences: string.Empty,
            SttCustomTerms: string.Empty);
    }

    private static int CountAssistantTurns(IReadOnlyList<VoicePrepTurn> history) =>
        history.Count(t => string.Equals(t.Role, "assistant", StringComparison.OrdinalIgnoreCase));

    private static bool HasAnyProperty(JsonElement obj, params string[] names)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            foreach (var name in names)
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string? TryGetStringProperty(JsonElement obj, string propertyName)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (!string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                return prop.Value.GetString();
            }

            if (prop.Value.ValueKind == JsonValueKind.Array)
            {
                var items = new List<string>();
                foreach (var item in prop.Value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var val = item.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(val))
                        {
                            items.Add(val);
                        }
                    }
                }

                if (items.Count > 0)
                {
                    return string.Equals(propertyName, "sttCustomTerms", StringComparison.OrdinalIgnoreCase)
                        ? string.Join(", ", items)
                        : string.Join(Environment.NewLine, items);
                }
            }
        }

        return null;
    }

    private static InvalidOperationException CreateFriendlyLlmException(
        HttpStatusCode statusCode,
        string body,
        string model,
        bool isOpenRouter)
    {
        var providerName = isOpenRouter ? "OpenRouter" : "Groq";
        return statusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                new InvalidOperationException($"{providerName} API Key недійсний (401). Перевір ключ у Налаштуваннях."),
            HttpStatusCode.TooManyRequests =>
                new InvalidOperationException($"Перевищено ліміт запитів {providerName} (429) для «{model}». Спробуй за кілька секунд."),
            HttpStatusCode.PaymentRequired =>
                new InvalidOperationException($"Модель «{model}» платна (402). Обери безкоштовну модель у Налаштуваннях."),
            _ =>
                new InvalidOperationException($"Помилка {providerName} ({(int)statusCode}) під час голосового інтерв'ю.")
        };
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_ownsGroqStt && _groqSttClient is IDisposable groqDisposable)
        {
            groqDisposable.Dispose();
        }

        if (_ownsOpenRouterStt && _openRouterSttClient is IDisposable orDisposable)
        {
            orDisposable.Dispose();
        }

        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
