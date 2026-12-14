using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using CheetingBar.Core.Config;
using CheetingBar.Core.Interfaces;
using CheetingBar.Core.Models;

namespace CheetingBar.Core.Bridge;

/// <summary>
/// High-speed streaming LLM bridge for OpenRouter Chat Completions API.
/// Uses HTTP/2 connection pooling, latency-optimized provider routing (provider.sort = "latency"),
/// unified OpenRouter reasoning effort controls with automatic HTTP 400 fallback,
/// and strictly RAM-only multi-turn conversation history.
/// </summary>
public sealed class OpenRouterLlmBridge : IOpenRouterBridge
{
    public const string ChatCompletionsEndpoint = "https://openrouter.ai/api/v1/chat/completions";
    private const string WarmupEndpoint = "https://openrouter.ai/api/v1/models";
    internal const int MaxHistoryMessages = 8;

    internal TimeSpan StreamFirstTokenTimeout { get; set; } = TimeSpan.FromSeconds(45);
    internal TimeSpan StreamChunkIdleTimeout { get; set; } = TimeSpan.FromSeconds(25);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly List<ChatMessage> _history = new();
    private readonly ConcurrentDictionary<string, byte> _modelsRejectingReasoning = new(StringComparer.OrdinalIgnoreCase);

    private string _apiKey = string.Empty;
    private string _model = AppSettings.DefaultOpenRouterLlmModel;
    private ReasoningEffortLevel _reasoningEffort = ReasoningEffortLevel.Auto;
    private CancellationTokenSource? _activeRequestCts;
    private BridgeStatus _currentStatus = BridgeStatus.Initial;
    private bool _started;
    private bool _disposed;

    public OpenRouterLlmBridge(HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = CloudHttpClientFactory.Create(TimeSpan.FromMinutes(2));
            _ownsHttpClient = true;
        }
    }

    public BridgeStatus CurrentStatus
    {
        get
        {
            lock (_stateLock)
            {
                return _currentStatus;
            }
        }
    }

    public event Action<BridgeStatus>? StatusChanged;
    public event Action<AnswerStreamUpdate>? AnswerUpdated;
    public event Action<string, string, string>? ErrorReceived;

    public void Configure(string apiKey, string model, ReasoningEffortLevel reasoningEffort)
    {
        lock (_stateLock)
        {
            _apiKey = (apiKey ?? string.Empty).Trim();
            _model = string.IsNullOrWhiteSpace(model)
                ? AppSettings.DefaultOpenRouterLlmModel
                : model.Trim();
            _reasoningEffort = Enum.IsDefined(typeof(ReasoningEffortLevel), reasoningEffort)
                ? reasoningEffort
                : ReasoningEffortLevel.Auto;
        }

        if (_started)
        {
            PublishIdleStatus();
            if (!string.IsNullOrWhiteSpace(_apiKey) && _ownsHttpClient)
            {
                CloudHttpClientFactory.WarmUpEndpointAsync(_httpClient, WarmupEndpoint);
            }
        }
    }

    public Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _started = true;
        PublishIdleStatus();
        if (_ownsHttpClient)
        {
            CloudHttpClientFactory.WarmUpEndpointAsync(_httpClient, WarmupEndpoint);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        CancelActiveRequest();
        _started = false;
        UpdateStatus(new BridgeStatus(
            BridgeConnectionState.Disconnected,
            IsConnected: false,
            ActiveModel: null,
            Busy: false,
            Message: "OpenRouter зупинено"));
        return Task.CompletedTask;
    }

    public Task<string> SendAskAsync(string prompt, bool isNewSession, CancellationToken ct = default)
        => SendAskAsync(prompt, isNewSession, image: null, systemPrompt: null, historyPrompt: null, ct);

    public Task<string> SendAskAsync(
        string prompt,
        bool isNewSession,
        CapturedScreenImage? image,
        CancellationToken ct = default)
        => SendAskAsync(prompt, isNewSession, image, systemPrompt: null, historyPrompt: null, ct);

    public async Task<string> SendAskAsync(
        string prompt,
        bool isNewSession,
        CapturedScreenImage? image,
        string? systemPrompt,
        string? historyPrompt,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(prompt))
        {
            throw new ArgumentException("Промпт не може бути порожнім.", nameof(prompt));
        }

        string apiKey;
        string model;
        ReasoningEffortLevel reasoningEffort;

        lock (_stateLock)
        {
            apiKey = _apiKey;
            model = _model;
            reasoningEffort = _reasoningEffort;
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Не вказано OpenRouter API Key. Відкрий ⚙ Налаштування та встав ключ з openrouter.ai/keys.");
        }

        CancelActiveRequest();

        await _requestGate.WaitAsync(ct).ConfigureAwait(false);
        var requestId = Guid.NewGuid().ToString("N");
        var sw = Stopwatch.StartNew();

        CancellationTokenSource linkedCts;
        lock (_stateLock)
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _activeRequestCts = linkedCts;
        }

        try
        {
            List<ChatMessage> snapshotMessages;
            lock (_stateLock)
            {
                if (isNewSession)
                {
                    _history.Clear();
                }

                bool hasSystemPrompt = !string.IsNullOrWhiteSpace(systemPrompt);
                snapshotMessages = new List<ChatMessage>(_history.Count + (hasSystemPrompt ? 2 : 1));
                if (hasSystemPrompt)
                {
                    snapshotMessages.Add(new ChatMessage("system", systemPrompt!));
                }

                snapshotMessages.AddRange(_history);
                snapshotMessages.Add(new ChatMessage("user", prompt));
            }

            UpdateStatus(new BridgeStatus(
                BridgeConnectionState.Streaming,
                IsConnected: true,
                ActiveModel: model,
                Busy: true,
                Message: $"Стрімінг ({ShortModelName(model)})..."));

            var answerText = await StreamWithReasoningFallbackAsync(
                    requestId,
                    apiKey,
                    model,
                    reasoningEffort,
                    snapshotMessages,
                    image,
                    sw,
                    linkedCts.Token)
                .ConfigureAwait(false);

            lock (_stateLock)
            {
                if (isNewSession)
                {
                    _history.Clear();
                }

                var storedUserPrompt = string.IsNullOrWhiteSpace(historyPrompt) ? prompt : historyPrompt;
                _history.Add(new ChatMessage("user", storedUserPrompt));
                if (!string.IsNullOrWhiteSpace(answerText))
                {
                    _history.Add(new ChatMessage("assistant", answerText));
                }

                TrimHistoryUnsafe();
            }

            AnswerUpdated?.Invoke(new AnswerStreamUpdate(
                requestId,
                answerText,
                IsFinal: true,
                ElapsedMs: sw.ElapsedMilliseconds));

            PublishIdleStatus();
            return requestId;
        }
        catch (OperationCanceledException)
        {
            PublishIdleStatus();
            throw;
        }
        catch (VisionNotSupportedException)
        {
            PublishIdleStatus();
            throw;
        }
        catch (Exception ex)
        {
            UpdateStatus(new BridgeStatus(
                BridgeConnectionState.Error,
                IsConnected: true,
                ActiveModel: model,
                Busy: false,
                Message: "Помилка OpenRouter"));
            ErrorReceived?.Invoke(requestId, "OPENROUTER_ERROR", ex.Message);
            throw;
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_activeRequestCts, linkedCts))
                {
                    _activeRequestCts = null;
                }
            }

            linkedCts.Dispose();
            _requestGate.Release();
        }
    }

    public Task<bool> SendNewChatAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        CancelActiveRequest();
        lock (_stateLock)
        {
            _history.Clear();
        }

        PublishIdleStatus();
        return Task.FromResult(true);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelActiveRequest();

        lock (_stateLock)
        {
            _history.Clear();
        }

        _requestGate.Dispose();
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }

        await Task.CompletedTask;
    }

    internal static bool IsImageUnsupportedError(HttpStatusCode statusCode, string? body)
    {
        if (statusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        if (body.Contains("image_url", StringComparison.OrdinalIgnoreCase) ||
            body.Contains("input_image", StringComparison.OrdinalIgnoreCase) ||
            body.Contains("image", StringComparison.OrdinalIgnoreCase) ||
            body.Contains("vision", StringComparison.OrdinalIgnoreCase) ||
            body.Contains("multimodal", StringComparison.OrdinalIgnoreCase) ||
            body.Contains("content must be a string", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return body.Contains("unsupported", StringComparison.OrdinalIgnoreCase) &&
               !body.Contains("reasoning", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string> StreamWithReasoningFallbackAsync(
        string requestId,
        string apiKey,
        string model,
        ReasoningEffortLevel reasoningEffort,
        List<ChatMessage> messages,
        CapturedScreenImage? image,
        Stopwatch sw,
        CancellationToken ct)
    {
        var includeReasoning =
            reasoningEffort != ReasoningEffortLevel.Auto &&
            !_modelsRejectingReasoning.ContainsKey(model);

        using var firstResponse = await SendChatRequestAsync(apiKey, model, reasoningEffort, includeReasoning, messages, image, ct)
            .ConfigureAwait(false);

        if (firstResponse.IsSuccessStatusCode)
        {
            return await ReadSseStreamAsync(requestId, model, firstResponse, sw, ct).ConfigureAwait(false);
        }

        string firstErrorBody = await firstResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (image is not null && IsImageUnsupportedError(firstResponse.StatusCode, firstErrorBody))
        {
            throw new VisionNotSupportedException(
                model,
                $"Модель «{model}» не підтримує зображення/скріншоти. Обери модель із позначкою [Vision] у ⚙ Налаштуваннях або вимкни захоплення екрана в режимі «Код».");
        }

        // If the selected model or upstream provider rejects the reasoning parameter with 400,
        // cache that fact and seamlessly retry once without the reasoning block.
        if (includeReasoning && firstResponse.StatusCode == HttpStatusCode.BadRequest)
        {
            _modelsRejectingReasoning[model] = 1;

            using var fallbackResponse = await SendChatRequestAsync(
                    apiKey,
                    model,
                    ReasoningEffortLevel.Auto,
                    includeReasoning: false,
                    messages,
                    image,
                    ct)
                .ConfigureAwait(false);

            if (fallbackResponse.IsSuccessStatusCode)
            {
                return await ReadSseStreamAsync(requestId, model, fallbackResponse, sw, ct).ConfigureAwait(false);
            }

            string fallbackErrorBody = await fallbackResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (image is not null && IsImageUnsupportedError(fallbackResponse.StatusCode, fallbackErrorBody))
            {
                throw new VisionNotSupportedException(
                    model,
                    $"Модель «{model}» не підтримує зображення/скріншоти. Обери модель із позначкою [Vision] у ⚙ Налаштуваннях або вимкни захоплення екрана в режимі «Код».");
            }

            throw CreateFriendlyException(fallbackResponse.StatusCode, fallbackErrorBody, model);
        }

        throw CreateFriendlyException(firstResponse.StatusCode, firstErrorBody, model);
    }

    private async Task<HttpResponseMessage> SendChatRequestAsync(
        string apiKey,
        string model,
        ReasoningEffortLevel reasoningEffort,
        bool includeReasoning,
        List<ChatMessage> messages,
        CapturedScreenImage? image,
        CancellationToken ct)
    {
        string jsonPayload = BuildRequestJson(model, reasoningEffort, includeReasoning, messages, image);

        using var request = new HttpRequestMessage(HttpMethod.Post, ChatCompletionsEndpoint)
        {
            Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
        };
        CloudHttpClientFactory.AddOpenRouterHeaders(request, apiKey);

        return await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
    }

    internal static string BuildRequestJson(
        string model,
        ReasoningEffortLevel reasoningEffort,
        bool includeReasoning,
        IReadOnlyList<ChatMessage> messages,
        CapturedScreenImage? image = null)
    {
        var serializedMessages = new object[messages.Count];
        for (int i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            bool attachImage = image is not null &&
                               image.JpegBytes.Length > 0 &&
                               i == messages.Count - 1 &&
                               string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase);

            if (attachImage)
            {
                string mime = string.IsNullOrWhiteSpace(image!.MimeType) ? "image/jpeg" : image.MimeType.Trim();
                string dataUri = $"data:{mime};base64,{Convert.ToBase64String(image.JpegBytes)}";

                serializedMessages[i] = new Dictionary<string, object?>
                {
                    ["role"] = m.Role,
                    ["content"] = new object[]
                    {
                        new Dictionary<string, string>
                        {
                            ["type"] = "text",
                            ["text"] = m.Content
                        },
                        new Dictionary<string, object>
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new Dictionary<string, string>
                            {
                                ["url"] = dataUri
                            }
                        }
                    }
                };
            }
            else
            {
                serializedMessages[i] = new Dictionary<string, string>
                {
                    ["role"] = m.Role,
                    ["content"] = m.Content
                };
            }
        }

        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["stream"] = true,
            ["messages"] = serializedMessages,
            ["provider"] = new Dictionary<string, object>
            {
                ["sort"] = "latency",
                ["allow_fallbacks"] = true
            }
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

            // exclude: true tells OpenRouter to keep internal thinking out of the teleprompter stream
            payload["reasoning"] = new Dictionary<string, object>
            {
                ["effort"] = effortValue,
                ["exclude"] = true
            };
        }

        return JsonSerializer.Serialize(payload);
    }

    private async Task<string> ReadSseStreamAsync(
        string requestId,
        string model,
        HttpResponseMessage response,
        Stopwatch sw,
        CancellationToken ct)
    {
        var fullText = new StringBuilder(1024);
        var thinkFilter = new ThinkTagStreamFilter();
        bool notifiedThinking = false;
        bool receivedContent = false;

        using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!ct.IsCancellationRequested)
        {
            string? line;
            var readTimeout = receivedContent ? StreamChunkIdleTimeout : StreamFirstTokenTimeout;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                readCts.CancelAfter(readTimeout);
                try
                {
                    line = await reader.ReadLineAsync(readCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    var partialTail = thinkFilter.Flush();
                    if (!string.IsNullOrEmpty(partialTail))
                    {
                        fullText.Append(partialTail);
                    }

                    if (fullText.Length > 0)
                    {
                        ErrorReceived?.Invoke(
                            requestId,
                            "STREAM_TIMEOUT",
                            "Стрім перервано через таймаут очікування — показано часткову відповідь.");
                        return fullText.ToString().Trim();
                    }

                    throw new TimeoutException(
                        "Модель не відповідає (таймаут стріму). Спробуй ще раз або перемкни модель.");
                }
            }

            if (line is null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line) || line.StartsWith(':'))
            {
                // Keepalive comment such as ": OPENROUTER PROCESSING"
                continue;
            }

            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string data = line[5..].Trim();
            if (string.IsNullOrEmpty(data))
            {
                continue;
            }

            if (string.Equals(data, "[DONE]", StringComparison.Ordinal))
            {
                break;
            }

            if (!TryParseSseChunk(data, out string? contentDelta, out bool hasReasoningDelta, out string? streamError))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(streamError))
            {
                throw new InvalidOperationException($"OpenRouter перервав генерацію: {streamError}");
            }

            if (!string.IsNullOrEmpty(contentDelta))
            {
                var visible = thinkFilter.ProcessDelta(contentDelta);
                if (!string.IsNullOrEmpty(visible))
                {
                    receivedContent = true;
                    fullText.Append(visible);
                    AnswerUpdated?.Invoke(new AnswerStreamUpdate(
                        requestId,
                        fullText.ToString(),
                        IsFinal: false,
                        ElapsedMs: sw.ElapsedMilliseconds));
                }
                else if (thinkFilter.IsInsideThink && !receivedContent && !notifiedThinking)
                {
                    notifiedThinking = true;
                    UpdateStatus(new BridgeStatus(
                        BridgeConnectionState.Streaming,
                        IsConnected: true,
                        ActiveModel: model,
                        Busy: true,
                        Message: $"Міркує ({ShortModelName(model)})..."));
                }
            }
            else if (hasReasoningDelta && !receivedContent && !notifiedThinking)
            {
                notifiedThinking = true;
                UpdateStatus(new BridgeStatus(
                    BridgeConnectionState.Streaming,
                    IsConnected: true,
                    ActiveModel: model,
                    Busy: true,
                    Message: $"Міркує ({ShortModelName(model)})..."));
            }
        }

        var tail = thinkFilter.Flush();
        if (!string.IsNullOrEmpty(tail))
        {
            fullText.Append(tail);
        }

        return fullText.ToString().Trim();
    }

    internal static bool TryParseSseChunk(
        string json,
        out string? contentDelta,
        out bool hasReasoningDelta,
        out string? streamError)
    {
        contentDelta = null;
        hasReasoningDelta = false;
        streamError = null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (root.TryGetProperty("error", out var errorObj))
            {
                if (errorObj.ValueKind == JsonValueKind.Object &&
                    errorObj.TryGetProperty("message", out var errMsg) &&
                    errMsg.ValueKind == JsonValueKind.String)
                {
                    streamError = errMsg.GetString();
                }
                else
                {
                    streamError = errorObj.ToString();
                }

                return true;
            }

            if (!root.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                return false;
            }

            var choice = choices[0];
            if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
            {
                if (delta.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.String)
                {
                    contentDelta = contentProp.GetString();
                }

                if ((delta.TryGetProperty("reasoning", out var rProp) && rProp.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(rProp.GetString())) ||
                    (delta.TryGetProperty("reasoning_content", out var rcProp) && rcProp.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(rcProp.GetString())))
                {
                    hasReasoningDelta = true;
                }

                return true;
            }

            // Some non-streaming fallback chunks use message.content
            if (choice.TryGetProperty("message", out var msg) &&
                msg.ValueKind == JsonValueKind.Object &&
                msg.TryGetProperty("content", out var msgContent) &&
                msgContent.ValueKind == JsonValueKind.String)
            {
                contentDelta = msgContent.GetString();
                return true;
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    private void TrimHistoryUnsafe()
    {
        while (_history.Count > MaxHistoryMessages)
        {
            if (_history.Count >= 2)
            {
                _history.RemoveRange(0, 2);
            }
            else
            {
                _history.RemoveAt(0);
            }
        }
    }

    private void PublishIdleStatus()
    {
        string apiKey;
        string model;
        lock (_stateLock)
        {
            apiKey = _apiKey;
            model = _model;
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            UpdateStatus(new BridgeStatus(
                BridgeConnectionState.Disconnected,
                IsConnected: false,
                ActiveModel: null,
                Busy: false,
                Message: "Встав OpenRouter Key у ⚙"));
        }
        else
        {
            UpdateStatus(new BridgeStatus(
                BridgeConnectionState.Ready,
                IsConnected: true,
                ActiveModel: model,
                Busy: false,
                Message: $"OpenRouter ({ShortModelName(model)})"));
        }
    }

    private void UpdateStatus(BridgeStatus status)
    {
        lock (_stateLock)
        {
            _currentStatus = status;
        }

        StatusChanged?.Invoke(status);
    }

    private void CancelActiveRequest()
    {
        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            cts = _activeRequestCts;
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // Ignore cancellation race.
            }
        }
    }

    internal static string ShortModelName(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return "free";
        }

        var trimmed = modelId.Trim();
        int slash = trimmed.IndexOf('/');
        var shortName = slash >= 0 && slash < trimmed.Length - 1
            ? trimmed[(slash + 1)..]
            : trimmed;

        return shortName.Length > 26 ? shortName[..25] + "…" : shortName;
    }

    private static InvalidOperationException CreateFriendlyException(HttpStatusCode statusCode, string body, string model)
    {
        var apiError = TryExtractErrorMessage(body);
        return statusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                new InvalidOperationException("OpenRouter API Key недійсний (401). Перевір ключ у ⚙ Налаштуваннях."),
            HttpStatusCode.PaymentRequired =>
                new InvalidOperationException($"Модель «{model}» потребує поповнення балансу (402). Обери безкоштовну модель (`:free`) у ⚙ Налаштуваннях."),
            HttpStatusCode.TooManyRequests =>
                new InvalidOperationException($"Ліміт запитів моделі «{model}» (429). Зачекай кілька секунд або вибери іншу `:free` модель."),
            HttpStatusCode.NotFound =>
                new InvalidOperationException($"Модель «{model}» більше не доступна на OpenRouter (404). Онови список моделей у ⚙ Налаштуваннях."),
            _ =>
                new InvalidOperationException(string.IsNullOrWhiteSpace(apiError)
                    ? $"Помилка OpenRouter ({(int)statusCode})."
                    : $"Помилка OpenRouter ({(int)statusCode}): {apiError}")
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
            // Ignore JSON parse errors.
        }

        return body.Length > 200 ? body[..200] : body;
    }

    internal sealed record ChatMessage(string Role, string Content);
}
