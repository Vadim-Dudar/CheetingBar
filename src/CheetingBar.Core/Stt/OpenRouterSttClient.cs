using System.Net;
using System.Text;
using System.Text.Json;
using CheetingBar.Core.Config;
using CheetingBar.Core.Interfaces;
using CheetingBar.Core.Models;

namespace CheetingBar.Core.Stt;

/// <summary>
/// Speech-to-text client powered by OpenRouter API.
/// Supports both dedicated transcription models (/api/v1/audio/transcriptions)
/// and multimodal audio-input chat models (/api/v1/chat/completions with input_audio).
/// </summary>
public sealed class OpenRouterSttClient : ICloudSttClient, IDisposable
{
    public const string TranscriptionsEndpoint = "https://openrouter.ai/api/v1/audio/transcriptions";
    public const string ChatCompletionsEndpoint = "https://openrouter.ai/api/v1/chat/completions";

    private const string TranscribeUkrainianAndEnglishPrompt =
        "Transcribe the speech in this audio clip verbatim. " +
        "Allowed languages: ONLY Ukrainian and English (primarily Ukrainian with possible English words, technical terms, or abbreviations in Latin script). " +
        "NEVER transcribe into Spanish, Russian, Polish, French, German, or any other language. " +
        "Return ONLY the spoken words with zero commentary, zero timestamps, zero quotes, and zero labels. " +
        "If there is only noise, unintelligible audio, or silence, return an empty string.";

    private const string TranscribeEnglishOnlyPrompt =
        "Transcribe the speech in this audio clip verbatim. " +
        "Allowed language: ONLY English (including technical terms and abbreviations). " +
        "NEVER transcribe into Spanish, Russian, or any other language. " +
        "Return ONLY the spoken words with zero commentary, zero timestamps, zero quotes, and zero labels. " +
        "If there is only noise, unintelligible audio, or silence, return an empty string.";

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    public OpenRouterSttClient(HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = CloudHttpClientFactory.Create(TimeSpan.FromSeconds(25));
            _ownsHttpClient = true;
        }
    }

    public SttProvider Provider => SttProvider.OpenRouter;

    public async Task<string> TranscribeWavAsync(
        byte[] wavBytes,
        AppSettings settings,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wavBytes);
        ArgumentNullException.ThrowIfNull(settings);

        if (wavBytes.Length <= 44)
        {
            return string.Empty;
        }

        var apiKey = settings.OpenRouterApiKey?.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Не вказано OpenRouter API Key для транскрибації. Додай ключ у Налаштуваннях.");
        }

        var model = string.IsNullOrWhiteSpace(settings.OpenRouterSttModel)
            ? AppSettings.DefaultOpenRouterSttModel
            : settings.OpenRouterSttModel.Trim();

        string base64Wav = Convert.ToBase64String(wavBytes);
        string language = AppSettings.NormalizeSttLanguage(settings.SttLanguage);

        if (settings.OpenRouterSttUsesTranscriptionEndpoint)
        {
            var whisperPrompt = GroqWhisperSttClient.BuildWhisperPrompt(language, settings);
            return await TranscribeViaDedicatedEndpointAsync(apiKey, model, base64Wav, language, whisperPrompt, ct)
                .ConfigureAwait(false);
        }

        return await TranscribeViaAudioChatAsync(apiKey, model, base64Wav, language, settings, ct)
            .ConfigureAwait(false);
    }

    private async Task<string> TranscribeViaDedicatedEndpointAsync(
        string apiKey,
        string model,
        string base64Wav,
        string language,
        string whisperPrompt,
        CancellationToken ct)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["input_audio"] = new Dictionary<string, string>
            {
                ["data"] = base64Wav,
                ["format"] = "wav"
            },
            ["response_format"] = "json",
            ["language"] = language,
            ["prompt"] = whisperPrompt
        };

        string json = JsonSerializer.Serialize(payload);
        using var request = new HttpRequestMessage(HttpMethod.Post, TranscriptionsEndpoint)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        CloudHttpClientFactory.AddOpenRouterHeaders(request, apiKey);

        using HttpResponseMessage response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
            .ConfigureAwait(false);

        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw CreateFriendlyException(response.StatusCode, body, model);
        }

        return GroqWhisperSttClient.ExtractTranscriptText(body);
    }

    private async Task<string> TranscribeViaAudioChatAsync(
        string apiKey,
        string model,
        string base64Wav,
        string language,
        AppSettings settings,
        CancellationToken ct)
    {
        var basePrompt = string.Equals(language, AppSettings.EnglishSttLanguage, StringComparison.OrdinalIgnoreCase)
            ? TranscribeEnglishOnlyPrompt
            : TranscribeUkrainianAndEnglishPrompt;
        var prompt = $"{basePrompt} Primary language hint: {language}.";

        var customTerms = GroqWhisperSttClient.ParseCustomTerms(settings.SttCustomTerms);
        if (customTerms.Count > 0)
        {
            prompt = $"{prompt} Important domain terms/names to spell accurately: {string.Join(", ", customTerms)}.";
        }

        var payload = new
        {
            model,
            temperature = 0.0,
            max_tokens = 256,
            provider = new
            {
                sort = "latency",
                allow_fallbacks = true
            },
            messages = new object[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = prompt },
                        new
                        {
                            type = "input_audio",
                            input_audio = new
                            {
                                data = base64Wav,
                                format = "wav"
                            }
                        }
                    }
                }
            }
        };

        string json = JsonSerializer.Serialize(payload);
        using var request = new HttpRequestMessage(HttpMethod.Post, ChatCompletionsEndpoint)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        CloudHttpClientFactory.AddOpenRouterHeaders(request, apiKey);

        using HttpResponseMessage response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
            .ConfigureAwait(false);

        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw CreateFriendlyException(response.StatusCode, body, model);
        }

        return ExtractChatTranscriptText(body);
    }

    internal static string ExtractChatTranscriptText(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return string.Empty;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0)
            {
                var first = choices[0];
                if (first.TryGetProperty("message", out var message) &&
                    message.TryGetProperty("content", out var content))
                {
                    if (content.ValueKind == JsonValueKind.String)
                    {
                        return content.GetString()?.Trim() ?? string.Empty;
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

                        return sb.ToString().Trim();
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed response.
        }

        return string.Empty;
    }

    private static InvalidOperationException CreateFriendlyException(HttpStatusCode statusCode, string body, string model)
    {
        var apiError = TryExtractErrorMessage(body);
        return statusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                new InvalidOperationException("OpenRouter API Key недійсний або не має доступу. Перевір ключ у Налаштуваннях."),
            HttpStatusCode.TooManyRequests =>
                new InvalidOperationException($"Ліміт запитів OpenRouter STT (429) для «{model}». Спробуй Groq Whisper або іншу модель."),
            HttpStatusCode.PaymentRequired =>
                new InvalidOperationException($"Модель «{model}» платна (402). Обери безкоштовну модель (:free) або Groq Whisper."),
            _ =>
                new InvalidOperationException(string.IsNullOrWhiteSpace(apiError)
                    ? $"Помилка OpenRouter STT ({(int)statusCode})."
                    : $"Помилка OpenRouter STT ({(int)statusCode}): {apiError}")
        };
    }

    private static string? TryExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var errorObj))
            {
                if (errorObj.ValueKind == JsonValueKind.Object &&
                    errorObj.TryGetProperty("message", out var msg) &&
                    msg.ValueKind == JsonValueKind.String)
                {
                    return msg.GetString();
                }

                if (errorObj.ValueKind == JsonValueKind.String)
                {
                    return errorObj.GetString();
                }
            }
        }
        catch
        {
            // Ignore parse errors.
        }

        return body.Length > 180 ? body[..180] : body;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
