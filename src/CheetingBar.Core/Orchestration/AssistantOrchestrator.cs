using CheetingBar.Core.Bridge;
using CheetingBar.Core.Interfaces;
using CheetingBar.Core.Models;
using CheetingBar.Core.Transcript;

namespace CheetingBar.Core.Orchestration;

public sealed class AssistantOrchestrator : IAssistantOrchestrator
{
    private const int FallbackRecentCount = 12;
    private static readonly TimeSpan ForwardEchoWindow = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetroactiveEchoWindow = TimeSpan.FromSeconds(3.5);

    private readonly ISpeechTranscriptionPipeline _audioPipeline;
    private readonly IGroqLlmBridge _groqBridge;
    private readonly IOpenRouterBridge _openRouterBridge;
    private readonly ISettingsStore _settingsStore;
    private readonly IOpenRouterModelCatalogService _modelCatalog;
    private readonly IScreenCaptureService? _screenCaptureService;
    private readonly TranscriptBuffer _transcriptBuffer = new(maxEntries: 300, maxAge: TimeSpan.FromMinutes(15));
    private readonly PromptBuilder _promptBuilder = new();
    private readonly SemaphoreSlim _askGate = new(1, 1);
    private readonly SemaphoreSlim _providerGate = new(1, 1);
    private readonly object _sessionLock = new();

    private ILlmBridge _activeBridge;
    private LlmProvider _currentProvider;
    private AnswerMode _currentMode;
    private CancellationTokenSource _sessionCts = new();
    private long _sessionId;
    private bool _hasSentInCurrentChat;
    private bool _disposed;

    public AppSettings Settings { get; private set; }

    public AnswerMode CurrentMode
    {
        get => _currentMode;
        set
        {
            if (_currentMode == value)
            {
                return;
            }

            _currentMode = value;
            ModeChanged?.Invoke(value);
        }
    }

    public LlmProvider CurrentProvider => _currentProvider;
    public bool IsPaused => _audioPipeline.IsPaused;
    public bool IsMicrophoneEnabled => Settings.CaptureMicrophone;
    public bool IsStreaming { get; private set; }
    public string ActiveBackend => _audioPipeline.ActiveBackend;
    public BridgeStatus BridgeStatus => _activeBridge.CurrentStatus;

    public event Action<TranscriptEntry>? TranscriptAdded;
    public event Action<AnswerStreamUpdate>? AnswerUpdated;
    public event Action<BridgeStatus>? BridgeStatusChanged;
    public event Action<string>? AudioStatusChanged;
    public event Action<string>? ErrorOccurred;
    public event Action<AnswerMode>? ModeChanged;
    public event Action<LlmProvider>? ProviderChanged;

    public AssistantOrchestrator(
        ISpeechTranscriptionPipeline audioPipeline,
        IGroqLlmBridge groqBridge,
        IOpenRouterBridge openRouterBridge,
        ISettingsStore settingsStore,
        IOpenRouterModelCatalogService modelCatalog,
        IScreenCaptureService? screenCaptureService = null)
    {
        _audioPipeline = audioPipeline ?? throw new ArgumentNullException(nameof(audioPipeline));
        _groqBridge = groqBridge ?? throw new ArgumentNullException(nameof(groqBridge));
        _openRouterBridge = openRouterBridge ?? throw new ArgumentNullException(nameof(openRouterBridge));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _modelCatalog = modelCatalog ?? throw new ArgumentNullException(nameof(modelCatalog));
        _screenCaptureService = screenCaptureService;

        Settings = _settingsStore.Load();
        _currentMode = Settings.DefaultAnswerMode;
        _currentProvider = Enum.IsDefined(typeof(LlmProvider), Settings.Provider)
            ? Settings.Provider
            : LlmProvider.Groq;
        _activeBridge = ResolveBridge(_currentProvider);

        ConfigureCloudBridges(Settings);

        _audioPipeline.UtteranceTranscribed += OnUtteranceTranscribed;
        _audioPipeline.StatusChanged += OnAudioStatusChanged;
        _audioPipeline.ErrorOccurred += OnAudioErrorOccurred;

        WireBridgeEvents(_groqBridge);
        WireBridgeEvents(_openRouterBridge);
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await StartActiveBridgeSafelyAsync(ct).ConfigureAwait(false);
        await StartAudioSafelyAsync(Settings, ct).ConfigureAwait(false);
    }

    public async Task UpdateSettingsAsync(AppSettings newSettings, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(newSettings);

        var previous = Settings;
        _settingsStore.Save(newSettings);
        var saved = _settingsStore.Load();
        Settings = saved;

        ConfigureCloudBridges(saved);

        var targetProvider = Enum.IsDefined(typeof(LlmProvider), saved.Provider)
            ? saved.Provider
            : LlmProvider.Groq;
        var providerChanged = targetProvider != _currentProvider;

        var groqLlmConfigChanged =
            !string.Equals(previous.GroqApiKey, saved.GroqApiKey, StringComparison.Ordinal) ||
            !string.Equals(previous.GroqLlmModel, saved.GroqLlmModel, StringComparison.Ordinal) ||
            previous.GroqReasoningEffort != saved.GroqReasoningEffort;

        var openRouterConfigChanged =
            !string.Equals(previous.OpenRouterApiKey, saved.OpenRouterApiKey, StringComparison.Ordinal) ||
            !string.Equals(previous.OpenRouterLlmModel, saved.OpenRouterLlmModel, StringComparison.Ordinal) ||
            previous.OpenRouterReasoningEffort != saved.OpenRouterReasoningEffort;

        if ((_currentProvider == LlmProvider.Groq && groqLlmConfigChanged) ||
            (_currentProvider == LlmProvider.OpenRouter && openRouterConfigChanged))
        {
            _hasSentInCurrentChat = false;
        }

        var sttConfigChanged =
            previous.SttProvider != saved.SttProvider ||
            !string.Equals(previous.GroqApiKey, saved.GroqApiKey, StringComparison.Ordinal) ||
            !string.Equals(previous.GroqSttModel, saved.GroqSttModel, StringComparison.Ordinal) ||
            !string.Equals(previous.OpenRouterApiKey, saved.OpenRouterApiKey, StringComparison.Ordinal) ||
            !string.Equals(previous.OpenRouterSttModel, saved.OpenRouterSttModel, StringComparison.Ordinal) ||
            previous.OpenRouterSttUsesTranscriptionEndpoint != saved.OpenRouterSttUsesTranscriptionEndpoint ||
            !string.Equals(previous.SttLanguage, saved.SttLanguage, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(previous.SttCustomTerms, saved.SttCustomTerms, StringComparison.Ordinal);

        var needsAudioRestart =
            sttConfigChanged ||
            !_audioPipeline.IsRunning ||
            !string.Equals(previous.LoopbackDeviceId, saved.LoopbackDeviceId, StringComparison.Ordinal) ||
            !string.Equals(previous.MicrophoneDeviceId, saved.MicrophoneDeviceId, StringComparison.Ordinal) ||
            previous.CaptureSystemAudio != saved.CaptureSystemAudio ||
            (saved.CaptureMicrophone && !previous.CaptureMicrophone);

        _audioPipeline.SetSuppressMicDuringSystemAudio(saved.SuppressMicDuringSystemAudio);
        _audioPipeline.SetMicrophoneEnabled(saved.CaptureMicrophone);

        if (providerChanged)
        {
            await SwitchActiveBridgeInternalAsync(targetProvider, ct).ConfigureAwait(false);
        }
        else if (_currentProvider == LlmProvider.Groq && groqLlmConfigChanged)
        {
            await _groqBridge.SendNewChatAsync(ct).ConfigureAwait(false);
            BridgeStatusChanged?.Invoke(_activeBridge.CurrentStatus);
        }
        else if (_currentProvider == LlmProvider.OpenRouter && openRouterConfigChanged)
        {
            await _openRouterBridge.SendNewChatAsync(ct).ConfigureAwait(false);
            BridgeStatusChanged?.Invoke(_activeBridge.CurrentStatus);
        }

        if (needsAudioRestart)
        {
            try
            {
                await _audioPipeline.StopAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke($"Помилка зупинки аудіо-конвеєра: {ex.Message}");
            }

            await StartAudioSafelyAsync(saved, ct).ConfigureAwait(false);
        }
    }

    public async Task SwitchProviderAsync(LlmProvider provider, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var updated = Settings.Clone();
        updated.Provider = provider;
        _settingsStore.Save(updated);
        Settings = _settingsStore.Load();

        ConfigureCloudBridges(Settings);

        if (provider == _currentProvider)
        {
            return;
        }

        await SwitchActiveBridgeInternalAsync(provider, ct).ConfigureAwait(false);
    }

    public async Task AskNowAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!await _askGate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return;
        }

        long askSessionId;
        CancellationTokenSource linkedCts;
        lock (_sessionLock)
        {
            askSessionId = Volatile.Read(ref _sessionId);
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _sessionCts.Token);
        }

        try
        {
            using (linkedCts)
            {
                CancellationToken linkedToken = linkedCts.Token;

                bool shouldCaptureScreen =
                    CurrentMode == AnswerMode.Code &&
                    Settings.CaptureScreenInCodeMode &&
                    _screenCaptureService is not null;

                Task flushTask = FlushPendingSpeechSafelyAsync(linkedToken);
                CapturedScreenImage? directImage = null;

                if (shouldCaptureScreen)
                {
                    Task<CapturedScreenImage?> captureTask = CaptureScreenSafelyAsync(linkedToken);
                    await Task.WhenAll(flushTask, captureTask).ConfigureAwait(false);
                    directImage = captureTask.Result;
                }
                else
                {
                    await flushTask.ConfigureAwait(false);
                }

                if (askSessionId != Volatile.Read(ref _sessionId))
                {
                    IsStreaming = false;
                    return;
                }

                var pending = _transcriptBuffer.GetPendingSinceLastSend();
                IReadOnlyList<TranscriptEntry>? fallback = pending.Count == 0
                    ? _transcriptBuffer.GetRecent(FallbackRecentCount)
                    : null;

                bool hasTranscript = pending.Count > 0 || (fallback is not null && fallback.Count > 0);

                if (!hasTranscript && directImage is null)
                {
                    var hint = Settings.HasActiveSttKey
                        ? "Поки що немає розпізнаних реплік. Дочекайся фрази викладача або перевір звук."
                        : "Розпізнавання ще не налаштоване: відкрий ⚙ Налаштування і встав Groq або OpenRouter API Key.";
                    ErrorOccurred?.Invoke(hint);
                    return;
                }

                var isFirstTurn = !_hasSentInCurrentChat;
                var turn = _promptBuilder.BuildTurnPrompt(
                    pending,
                    CurrentMode,
                    Settings.SessionContext,
                    fallback,
                    Settings.PrepExpectedQuestions,
                    Settings.PrepTeacherPreferences,
                    screenContext: null,
                    hasScreenImage: directImage is not null);

                if (askSessionId != Volatile.Read(ref _sessionId))
                {
                    IsStreaming = false;
                    return;
                }

                var bridge = _activeBridge;
                IsStreaming = true;
                try
                {
                    await bridge.SendAskAsync(
                        turn.UserPrompt,
                        isFirstTurn,
                        directImage,
                        turn.SystemPrompt,
                        turn.HistoryUserPrompt,
                        linkedToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (askSessionId != Volatile.Read(ref _sessionId))
                {
                    IsStreaming = false;
                    return;
                }
                catch (OperationCanceledException)
                {
                    IsStreaming = false;
                    throw;
                }
                catch (VisionNotSupportedException ex) when (directImage is not null)
                {
                    if (askSessionId != Volatile.Read(ref _sessionId))
                    {
                        IsStreaming = false;
                        return;
                    }

                    if (!hasTranscript)
                    {
                        IsStreaming = false;
                        ErrorOccurred?.Invoke(ex.Message);
                        return;
                    }

                    ErrorOccurred?.Invoke($"Модель «{ex.Model}» не підтримує скріншоти — відповідаю лише за голосом. Обери [Vision] модель у ⚙.");
                    var textOnlyTurn = _promptBuilder.BuildTurnPrompt(
                        pending,
                        CurrentMode,
                        Settings.SessionContext,
                        fallback,
                        Settings.PrepExpectedQuestions,
                        Settings.PrepTeacherPreferences,
                        screenContext: null,
                        hasScreenImage: false);

                    try
                    {
                        await bridge.SendAskAsync(
                            textOnlyTurn.UserPrompt,
                            isFirstTurn,
                            image: null,
                            textOnlyTurn.SystemPrompt,
                            textOnlyTurn.HistoryUserPrompt,
                            linkedToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (askSessionId != Volatile.Read(ref _sessionId))
                    {
                        IsStreaming = false;
                        return;
                    }
                    catch (OperationCanceledException)
                    {
                        IsStreaming = false;
                        throw;
                    }
                    catch (Exception retryEx)
                    {
                        IsStreaming = false;
                        if (askSessionId == Volatile.Read(ref _sessionId))
                        {
                            ErrorOccurred?.Invoke(retryEx.Message);
                        }

                        return;
                    }
                }
                catch (Exception ex)
                {
                    IsStreaming = false;
                    if (askSessionId == Volatile.Read(ref _sessionId))
                    {
                        ErrorOccurred?.Invoke(ex.Message);
                    }

                    return;
                }

                if (askSessionId != Volatile.Read(ref _sessionId))
                {
                    IsStreaming = false;
                    return;
                }

                if (pending.Count > 0)
                {
                    _transcriptBuffer.MarkSentUpTo(pending[^1].Id);
                }

                _hasSentInCurrentChat = true;
            }
        }
        catch (OperationCanceledException) when (askSessionId != Volatile.Read(ref _sessionId))
        {
            IsStreaming = false;
        }
        finally
        {
            _askGate.Release();
        }
    }

    public async Task StartNewChatAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        CancellationTokenSource oldCts;
        lock (_sessionLock)
        {
            Interlocked.Increment(ref _sessionId);
            oldCts = _sessionCts;
            _sessionCts = new CancellationTokenSource();
        }

        try
        {
            oldCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore if already disposed
        }
        finally
        {
            oldCts.Dispose();
        }

        _audioPipeline.ResetSession();

        _transcriptBuffer.Clear();
        _hasSentInCurrentChat = false;
        IsStreaming = false;

        AnswerUpdated?.Invoke(new AnswerStreamUpdate(string.Empty, string.Empty, IsFinal: true, ElapsedMs: 0));

        var activeBridge = _activeBridge;
        var groqTask = TrySendNewChatAsync(_groqBridge, ct);
        var openRouterTask = TrySendNewChatAsync(_openRouterBridge, ct);
        await Task.WhenAll(groqTask, openRouterTask).ConfigureAwait(false);

        var activeResult = ReferenceEquals(activeBridge, _groqBridge)
            ? groqTask.Result
            : openRouterTask.Result;

        if (activeResult.Error is not null)
        {
            ErrorOccurred?.Invoke($"Буфер очищено, але виникла помилка нового чату: {activeResult.Error.Message}");
        }
        else if (!activeResult.Ok)
        {
            var providerName = GetProviderDisplayName(_currentProvider);
            ErrorOccurred?.Invoke($"Буфер очищено, але не вдалося підтвердити відкриття нового чату в {providerName}.");
        }
    }

    public void TogglePause()
    {
        if (_disposed)
        {
            return;
        }

        var nextPaused = !_audioPipeline.IsPaused;
        _audioPipeline.SetPaused(nextPaused);
        AudioStatusChanged?.Invoke(nextPaused ? "Пауза" : $"Слухаю ({_audioPipeline.ActiveBackend})");
    }

    public bool ToggleMicrophone()
    {
        if (_disposed)
        {
            return Settings.CaptureMicrophone;
        }

        var nextEnabled = !Settings.CaptureMicrophone;
        var updated = Settings.Clone();
        updated.CaptureMicrophone = nextEnabled;
        try
        {
            _settingsStore.Save(updated);
            Settings = _settingsStore.Load();
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"Не вдалося зберегти налаштування мікрофона: {ex.Message}");
            Settings = updated;
        }

        _audioPipeline.SetMicrophoneEnabled(nextEnabled);
        return nextEnabled;
    }

    public AnswerMode CycleMode()
    {
        var next = CurrentMode switch
        {
            AnswerMode.Short => AnswerMode.Detailed,
            AnswerMode.Detailed => AnswerMode.Code,
            AnswerMode.Code => AnswerMode.Short,
            _ => AnswerMode.Short
        };

        CurrentMode = next;
        return next;
    }

    public IReadOnlyList<AudioDeviceInfo> GetOutputDevices() => _audioPipeline.GetOutputDevices();

    public IReadOnlyList<AudioDeviceInfo> GetInputDevices() => _audioPipeline.GetInputDevices();

    public Task<OpenRouterCatalogSnapshot> GetOpenRouterCatalogAsync(
        string? apiKey = null,
        bool forceRefresh = false,
        CancellationToken ct = default)
        => _modelCatalog.GetCatalogAsync(apiKey ?? Settings.OpenRouterApiKey, forceRefresh, ct);

    public Task<IReadOnlyList<GroqModelInfo>> GetGroqChatModelsAsync(
        string? apiKey = null,
        bool forceRefresh = false,
        CancellationToken ct = default)
        => _modelCatalog.GetGroqChatModelsAsync(apiKey ?? Settings.GroqApiKey, forceRefresh, ct);

    public Task<ApiConnectionCheckResult> TestOpenRouterKeyAsync(string apiKey, CancellationToken ct = default)
        => _modelCatalog.TestOpenRouterKeyAsync(apiKey, ct);

    public Task<ApiConnectionCheckResult> TestGroqKeyAsync(string apiKey, CancellationToken ct = default)
        => _modelCatalog.TestGroqKeyAsync(apiKey, ct);

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        CancellationTokenSource? sessionCtsToDispose;
        lock (_sessionLock)
        {
            Interlocked.Increment(ref _sessionId);
            sessionCtsToDispose = _sessionCts;
        }

        try
        {
            sessionCtsToDispose?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore
        }
        finally
        {
            sessionCtsToDispose?.Dispose();
        }

        _audioPipeline.UtteranceTranscribed -= OnUtteranceTranscribed;
        _audioPipeline.StatusChanged -= OnAudioStatusChanged;
        _audioPipeline.ErrorOccurred -= OnAudioErrorOccurred;

        _transcriptBuffer.Clear();
        _hasSentInCurrentChat = false;
        IsStreaming = false;

        try
        {
            await _audioPipeline.StopAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore shutdown errors.
        }

        try
        {
            await _audioPipeline.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore dispose errors.
        }

        await DisposeBridgeSafelyAsync(_groqBridge).ConfigureAwait(false);
        await DisposeBridgeSafelyAsync(_openRouterBridge).ConfigureAwait(false);
        (_modelCatalog as IDisposable)?.Dispose();

        _askGate.Dispose();
        _providerGate.Dispose();
    }

    private async Task FlushPendingSpeechSafelyAsync(CancellationToken ct)
    {
        try
        {
            await _audioPipeline.FlushPendingSpeechAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"Не вдалося дообробити поточну фразу: {ex.Message}");
        }
    }

    private async Task<CapturedScreenImage?> CaptureScreenSafelyAsync(CancellationToken ct)
    {
        try
        {
            return await _screenCaptureService!.CaptureActiveScreenAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"Не вдалося захопити екран: {ex.Message}");
            return null;
        }
    }

    private static async Task<(bool Ok, Exception? Error)> TrySendNewChatAsync(ILlmBridge bridge, CancellationToken ct)
    {
        try
        {
            bool ok = await bridge.SendNewChatAsync(ct).ConfigureAwait(false);
            return (ok, null);
        }
        catch (Exception ex)
        {
            return (false, ex);
        }
    }

    private void ConfigureCloudBridges(AppSettings settings)
    {
        _groqBridge.Configure(
            settings.GroqApiKey,
            settings.GroqLlmModel,
            settings.GroqReasoningEffort);

        _openRouterBridge.Configure(
            settings.OpenRouterApiKey,
            settings.OpenRouterLlmModel,
            settings.OpenRouterReasoningEffort);
    }

    private ILlmBridge ResolveBridge(LlmProvider provider) => provider switch
    {
        LlmProvider.Groq => _groqBridge,
        LlmProvider.OpenRouter => _openRouterBridge,
        _ => _groqBridge
    };

    private static string GetProviderDisplayName(LlmProvider provider) => provider switch
    {
        LlmProvider.Groq => "Groq",
        LlmProvider.OpenRouter => "OpenRouter",
        _ => "Groq"
    };

    private async Task SwitchActiveBridgeInternalAsync(LlmProvider targetProvider, CancellationToken ct)
    {
        await _providerGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var previousBridge = _activeBridge;
            var nextBridge = ResolveBridge(targetProvider);

            _currentProvider = targetProvider;
            _activeBridge = nextBridge;
            _hasSentInCurrentChat = false;
            IsStreaming = false;

            ProviderChanged?.Invoke(targetProvider);

            if (!ReferenceEquals(previousBridge, nextBridge))
            {
                try
                {
                    await previousBridge.StopAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Ignore errors stopping previous bridge.
                }
            }

            await StartActiveBridgeSafelyAsync(ct).ConfigureAwait(false);
            BridgeStatusChanged?.Invoke(_activeBridge.CurrentStatus);
        }
        finally
        {
            _providerGate.Release();
        }
    }

    private async Task StartActiveBridgeSafelyAsync(CancellationToken ct)
    {
        try
        {
            await _activeBridge.StartAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke(ex.Message);
        }
    }

    private static async Task DisposeBridgeSafelyAsync(ILlmBridge bridge)
    {
        try
        {
            await bridge.StopAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore shutdown errors.
        }

        try
        {
            await bridge.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore dispose errors.
        }
    }

    private void WireBridgeEvents(ILlmBridge bridge)
    {
        bridge.StatusChanged += status => OnBridgeStatusChanged(bridge, status);
        bridge.AnswerUpdated += update => OnBridgeAnswerUpdated(bridge, update);
        bridge.ErrorReceived += (requestId, code, message) => OnBridgeErrorReceived(bridge, requestId, code, message);
    }

    private async Task StartAudioSafelyAsync(AppSettings settings, CancellationToken ct)
    {
        try
        {
            await _audioPipeline.StartAsync(settings, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Startup cancelled.
        }
        catch (Exception ex)
        {
            var message = $"Помилка запуску розпізнавання мовлення: {ex.Message}";
            AudioStatusChanged?.Invoke("Помилка аудіо");
            ErrorOccurred?.Invoke(message);
        }
    }

    private void OnUtteranceTranscribed(SpeakerChannel channel, string text)
    {
        if (_disposed || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;

        if (channel == SpeakerChannel.User)
        {
            var recentTeacher = _transcriptBuffer.GetRecentByChannel(SpeakerChannel.Teacher, ForwardEchoWindow, now);
            if (recentTeacher.Count > 0)
            {
                for (var i = 0; i < recentTeacher.Count; i++)
                {
                    if (EchoTranscriptFilter.IsEchoOf(text, recentTeacher[i].Text))
                    {
                        return;
                    }
                }

                if (recentTeacher.Count > 1)
                {
                    var combined = string.Join(" ", recentTeacher.Select(e => e.Text));
                    if (EchoTranscriptFilter.IsEchoOf(text, combined))
                    {
                        return;
                    }
                }
            }
        }
        else if (channel == SpeakerChannel.Teacher)
        {
            _transcriptBuffer.RemoveRecentMatching(
                SpeakerChannel.User,
                RetroactiveEchoWindow,
                userEntry => EchoTranscriptFilter.IsEchoOf(userEntry.Text, text),
                now);
        }

        var entry = _transcriptBuffer.Add(channel, text, now);
        TranscriptAdded?.Invoke(entry);
    }

    private void OnAudioStatusChanged(string status)
    {
        if (!_disposed)
        {
            AudioStatusChanged?.Invoke(status);
        }
    }

    private void OnAudioErrorOccurred(string error)
    {
        if (!_disposed)
        {
            ErrorOccurred?.Invoke(error);
        }
    }

    private void OnBridgeStatusChanged(ILlmBridge sourceBridge, BridgeStatus status)
    {
        if (_disposed || !ReferenceEquals(sourceBridge, _activeBridge))
        {
            return;
        }

        if (!status.IsConnected || !status.Busy)
        {
            IsStreaming = status.Busy;
        }

        BridgeStatusChanged?.Invoke(status);
    }

    private void OnBridgeAnswerUpdated(ILlmBridge sourceBridge, AnswerStreamUpdate update)
    {
        if (_disposed || !ReferenceEquals(sourceBridge, _activeBridge))
        {
            return;
        }

        IsStreaming = !update.IsFinal;
        AnswerUpdated?.Invoke(update);
    }

    private void OnBridgeErrorReceived(ILlmBridge sourceBridge, string requestId, string code, string message)
    {
        if (_disposed || !ReferenceEquals(sourceBridge, _activeBridge))
        {
            return;
        }

        IsStreaming = false;
        var providerName = GetProviderDisplayName(_currentProvider);
        var text = string.IsNullOrWhiteSpace(message)
            ? $"Помилка {providerName} ({code})"
            : message;
        ErrorOccurred?.Invoke(text);
    }
}
