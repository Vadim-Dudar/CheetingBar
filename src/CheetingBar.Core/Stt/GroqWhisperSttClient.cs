using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CheetingBar.Core.Config;
using CheetingBar.Core.Interfaces;
using CheetingBar.Core.Models;

namespace CheetingBar.Core.Stt;

/// <summary>
/// Fast speech-to-text client powered by Groq Console Whisper API
/// (whisper-large-v3-turbo / whisper-large-v3).
/// </summary>
public sealed class GroqWhisperSttClient : ICloudSttClient, IDisposable
{
    public const string TranscriptionsEndpoint = "https://api.groq.com/openai/v1/audio/transcriptions";

    internal const string UkrainianPromptBase =
        "Розмова українською мовою з англійськими словами, термінами та абревіатурами: API, HTTP, SQL, REST, JSON, TCP, UDP, Git, Docker, CI/CD.";

    internal const string EnglishPromptBase =
        "English technical conversation with abbreviations and terms: API, HTTP, SQL, REST, JSON, TCP, UDP, Git, Docker, CI/CD.";

    private const int MaxPromptLength = 420;
    private const int MaxCustomTermsCount = 20;
    private const int MaxCustomTermLength = 40;
    private const double MaxNoSpeechProbability = 0.72;
    private const double UncertainNoSpeechProbability = 0.50;
    private const double UncertainMinAvgLogProb = -0.85;
    private const double HardMinAvgLogProb = -1.20;
    private const double MaxCompressionRatio = 2.4;

    private static readonly char[] CustomTermSeparators = [',', ';', '\r', '\n'];

    private static readonly Regex LatinTechTermRegex = new(
        @"\b[A-Za-z][A-Za-z0-9+#./_-]{1,23}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static readonly IReadOnlyList<string> AvailableModels =
    [
        "whisper-large-v3",
        "whisper-large-v3-turbo"
    ];

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    public GroqWhisperSttClient(HttpClient? httpClient = null)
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

    public SttProvider Provider => SttProvider.Groq;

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

        var apiKey = settings.GroqApiKey?.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Не вказано Groq API Key. Додай його в Налаштуваннях або перемкни STT на OpenRouter.");
        }

        var model = string.IsNullOrWhiteSpace(settings.GroqSttModel)
            ? AppSettings.DefaultGroqSttModel
            : settings.GroqSttModel.Trim();

        var language = AppSettings.NormalizeSttLanguage(settings.SttLanguage);
        var prompt = BuildWhisperPrompt(language, settings);

        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(wavBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(fileContent, "file", "audio.wav");
        form.Add(new StringContent(model), "model");
        form.Add(new StringContent("verbose_json"), "response_format");
        form.Add(new StringContent("0"), "temperature");
        form.Add(new StringContent(language), "language");
        form.Add(new StringContent(prompt), "prompt");

        using var request = new HttpRequestMessage(HttpMethod.Post, TranscriptionsEndpoint)
        {
            Content = form
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using HttpResponseMessage response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
            .ConfigureAwait(false);

        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw CreateFriendlyException(response.StatusCode, body, model);
        }

        return ExtractTranscriptText(body);
    }

    public static string BuildWhisperPrompt(string normalizedLanguage, AppSettings? settings = null)
    {
        var basePrompt = string.Equals(normalizedLanguage, AppSettings.EnglishSttLanguage, StringComparison.OrdinalIgnoreCase)
            ? EnglishPromptBase
            : UkrainianPromptBase;

        if (settings is null)
        {
            return basePrompt;
        }

        var customTerms = ParseCustomTerms(settings.SttCustomTerms);
        var autoTerms = (string.IsNullOrWhiteSpace(settings.SessionContext) &&
                         string.IsNullOrWhiteSpace(settings.PrepExpectedQuestions))
            ? []
            : ExtractLatinTechTerms(settings.SessionContext, settings.PrepExpectedQuestions, basePrompt);

        if (customTerms.Count == 0 && autoTerms.Count == 0)
        {
            return basePrompt;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder(basePrompt.TrimEnd('.'), MaxPromptLength + 32);

        void AppendTerm(string term)
        {
            if (string.IsNullOrWhiteSpace(term) ||
                !seen.Add(term) ||
                basePrompt.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (sb.Length + term.Length + 3 > MaxPromptLength)
            {
                return;
            }

            sb.Append(", ").Append(term);
        }

        foreach (var term in customTerms)
        {
            AppendTerm(term);
        }

        foreach (var term in autoTerms)
        {
            AppendTerm(term);
        }

        sb.Append('.');
        return sb.ToString();
    }

    internal static IReadOnlyList<string> ParseCustomTerms(string? rawTerms)
    {
        if (string.IsNullOrWhiteSpace(rawTerms))
        {
            return [];
        }

        var terms = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var part in rawTerms.Split(CustomTermSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (terms.Count >= MaxCustomTermsCount)
            {
                break;
            }

            var term = part.Trim();
            if (term.Length == 0)
            {
                continue;
            }

            if (term.Length > MaxCustomTermLength)
            {
                term = term[..MaxCustomTermLength].Trim();
                if (term.Length == 0)
                {
                    continue;
                }
            }

            if (seen.Add(term))
            {
                terms.Add(term);
            }
        }

        return terms;
    }

    internal static bool IsPromptEcho(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        if (trimmed.Length < 12)
        {
            return false;
        }

        return UkrainianPromptBase.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
               EnglishPromptBase.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("Розмова українською мовою з англійськими словами", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Contains("English technical conversation with abbreviations", StringComparison.OrdinalIgnoreCase);
    }

    internal static string ExtractTranscriptText(string jsonOrText)
    {
        if (string.IsNullOrWhiteSpace(jsonOrText))
        {
            return string.Empty;
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonOrText);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("segments", out var segmentsProp) &&
                    segmentsProp.ValueKind == JsonValueKind.Array &&
                    segmentsProp.GetArrayLength() > 0)
                {
                    return ExtractFilteredSegmentsText(segmentsProp);
                }

                if (doc.RootElement.TryGetProperty("text", out var textProp) &&
                    textProp.ValueKind == JsonValueKind.String)
                {
                    var text = textProp.GetString()?.Trim() ?? string.Empty;
                    return IsPromptEcho(text) ? string.Empty : text;
                }

                return string.Empty;
            }
        }
        catch (JsonException)
        {
            // Fall through if server returned plain text.
        }

        var plain = jsonOrText.Trim();
        return IsPromptEcho(plain) ? string.Empty : plain;
    }

    private static string ExtractFilteredSegmentsText(JsonElement segmentsProp)
    {
        var sb = new StringBuilder();

        foreach (var segment in segmentsProp.EnumerateArray())
        {
            if (segment.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!segment.TryGetProperty("text", out var textProp) ||
                textProp.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var segText = textProp.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(segText) || IsPromptEcho(segText))
            {
                continue;
            }

            double? noSpeechProb = TryGetDouble(segment, "no_speech_prob");
            double? avgLogProb = TryGetDouble(segment, "avg_logprob");
            double? compressionRatio = TryGetDouble(segment, "compression_ratio");

            if (noSpeechProb is >= MaxNoSpeechProbability)
            {
                continue;
            }

            if (noSpeechProb is >= UncertainNoSpeechProbability &&
                avgLogProb is <= UncertainMinAvgLogProb)
            {
                continue;
            }

            if (avgLogProb is <= HardMinAvgLogProb)
            {
                continue;
            }

            if (compressionRatio is >= MaxCompressionRatio && segText.Length >= 18)
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append(' ');
            }

            sb.Append(segText);
        }

        return sb.ToString().Trim();
    }

    private static double? TryGetDouble(JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out var prop) &&
            prop.ValueKind == JsonValueKind.Number &&
            prop.TryGetDouble(out var value) &&
            double.IsFinite(value))
        {
            return value;
        }

        return null;
    }

    private static List<string> ExtractLatinTechTerms(string? sessionContext, string? expectedQuestions, string existingPrompt)
    {
        var terms = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Scan(string? source)
        {
            if (string.IsNullOrWhiteSpace(source) || terms.Count >= 10)
            {
                return;
            }

            foreach (Match match in LatinTechTermRegex.Matches(source))
            {
                if (terms.Count >= 10)
                {
                    break;
                }

                var token = match.Value.Trim('.', '_', '-', '/');
                if (token.Length < 2 || token.Length > 24)
                {
                    continue;
                }

                if (existingPrompt.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (seen.Add(token))
                {
                    terms.Add(token);
                }
            }
        }

        Scan(sessionContext);
        Scan(expectedQuestions);
        return terms;
    }

    private static InvalidOperationException CreateFriendlyException(HttpStatusCode statusCode, string body, string model)
    {
        var apiError = TryExtractErrorMessage(body);
        return statusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                new InvalidOperationException("Groq API Key недійсний або заблокований. Перевір ключ у Налаштуваннях."),
            HttpStatusCode.TooManyRequests =>
                new InvalidOperationException("Перевищено безкоштовний ліміт запитів Groq STT (429). Зачекай кілька секунд або перемкни модель."),
            HttpStatusCode.NotFound =>
                new InvalidOperationException($"Модель Groq STT «{model}» не знайдена."),
            _ =>
                new InvalidOperationException(string.IsNullOrWhiteSpace(apiError)
                    ? $"Помилка Groq STT ({(int)statusCode})."
                    : $"Помилка Groq STT ({(int)statusCode}): {apiError}")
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
            // Ignore JSON parse failures.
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
