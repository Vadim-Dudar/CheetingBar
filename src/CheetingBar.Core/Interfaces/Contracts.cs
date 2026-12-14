using CheetingBar.Core.Models;

namespace CheetingBar.Core.Interfaces;

public interface ICloudSttClient
{
    SttProvider Provider { get; }

    Task<string> TranscribeWavAsync(
        byte[] wavBytes,
        AppSettings settings,
        CancellationToken ct = default);
}

public interface ISpeechTranscriptionPipeline : IAsyncDisposable
{
    bool IsRunning { get; }
    bool IsPaused { get; }
    string ActiveBackend { get; }
    string? LastError { get; }

    event Action<SpeakerChannel, string>? UtteranceTranscribed;
    event Action<string>? StatusChanged;
    event Action<string>? ErrorOccurred;

    IReadOnlyList<AudioDeviceInfo> GetOutputDevices();
    IReadOnlyList<AudioDeviceInfo> GetInputDevices();

    Task StartAsync(AppSettings settings, CancellationToken ct = default);
    Task StopAsync();
    void SetPaused(bool paused);
    void SetMicrophoneEnabled(bool enabled) { }
    void SetSuppressMicDuringSystemAudio(bool suppress) { }
    void ResetSession() { }
    Task FlushPendingSpeechAsync(CancellationToken ct = default);
}

public interface ILlmBridge : IAsyncDisposable
{
    BridgeStatus CurrentStatus { get; }

    event Action<BridgeStatus>? StatusChanged;
    event Action<AnswerStreamUpdate>? AnswerUpdated;
    event Action<string, string, string>? ErrorReceived;

    Task StartAsync(CancellationToken ct = default);
    Task StopAsync();
    Task<string> SendAskAsync(string prompt, bool isNewSession, CancellationToken ct = default);

    Task<string> SendAskAsync(
        string prompt,
        bool isNewSession,
        CapturedScreenImage? image,
        CancellationToken ct = default) => SendAskAsync(prompt, isNewSession, ct);

    Task<string> SendAskAsync(
        string prompt,
        bool isNewSession,
        CapturedScreenImage? image,
        string? systemPrompt,
        string? historyPrompt,
        CancellationToken ct = default) => SendAskAsync(prompt, isNewSession, image, ct);

    Task<bool> SendNewChatAsync(CancellationToken ct = default);
}

public interface IScreenCaptureService
{
    Task<CapturedScreenImage?> CaptureActiveScreenAsync(CancellationToken ct = default);
}

public interface IVoicePrepInterviewService : IDisposable
{
    Task<string> TranscribeVoiceAsync(
        byte[] wavBytes,
        AppSettings settings,
        CancellationToken ct = default);

    Task<VoicePrepStepResult> AdvanceInterviewAsync(
        IReadOnlyList<VoicePrepTurn> history,
        AppSettings settings,
        CancellationToken ct = default);

    Task<VoicePrepSynthesis> ForceSynthesizeAsync(
        IReadOnlyList<VoicePrepTurn> history,
        AppSettings settings,
        CancellationToken ct = default);
}

public interface IOpenRouterBridge : ILlmBridge
{
    void Configure(string apiKey, string model, ReasoningEffortLevel reasoningEffort);
}

public interface IGroqLlmBridge : ILlmBridge
{
    void Configure(string apiKey, string model, ReasoningEffortLevel reasoningEffort);
}

public interface IOpenRouterModelCatalogService
{
    Task<OpenRouterCatalogSnapshot> GetCatalogAsync(
        string? apiKey = null,
        bool forceRefresh = false,
        CancellationToken ct = default);

    Task<IReadOnlyList<GroqModelInfo>> GetGroqChatModelsAsync(
        string? apiKey = null,
        bool forceRefresh = false,
        CancellationToken ct = default);

    Task<ApiConnectionCheckResult> TestOpenRouterKeyAsync(
        string apiKey,
        CancellationToken ct = default);

    Task<ApiConnectionCheckResult> TestGroqKeyAsync(
        string apiKey,
        CancellationToken ct = default);
}

public interface ISettingsStore
{
    string SettingsFilePath { get; }
    AppSettings Load();
    void Save(AppSettings settings);
}

public interface IAssistantOrchestrator : IAsyncDisposable
{
    AppSettings Settings { get; }
    AnswerMode CurrentMode { get; set; }
    LlmProvider CurrentProvider { get; }
    bool IsPaused { get; }
    bool IsMicrophoneEnabled { get; }
    bool IsStreaming { get; }
    string ActiveBackend { get; }
    BridgeStatus BridgeStatus { get; }

    event Action<TranscriptEntry>? TranscriptAdded;
    event Action<AnswerStreamUpdate>? AnswerUpdated;
    event Action<BridgeStatus>? BridgeStatusChanged;
    event Action<string>? AudioStatusChanged;
    event Action<string>? ErrorOccurred;
    event Action<AnswerMode>? ModeChanged;
    event Action<LlmProvider>? ProviderChanged;

    Task StartAsync(CancellationToken ct = default);
    Task UpdateSettingsAsync(AppSettings newSettings, CancellationToken ct = default);
    Task SwitchProviderAsync(LlmProvider provider, CancellationToken ct = default);
    Task AskNowAsync(CancellationToken ct = default);
    Task StartNewChatAsync(CancellationToken ct = default);
    void TogglePause();
    bool ToggleMicrophone();
    AnswerMode CycleMode();
    IReadOnlyList<AudioDeviceInfo> GetOutputDevices();
    IReadOnlyList<AudioDeviceInfo> GetInputDevices();
    Task<OpenRouterCatalogSnapshot> GetOpenRouterCatalogAsync(string? apiKey = null, bool forceRefresh = false, CancellationToken ct = default);
    Task<IReadOnlyList<GroqModelInfo>> GetGroqChatModelsAsync(string? apiKey = null, bool forceRefresh = false, CancellationToken ct = default);
    Task<ApiConnectionCheckResult> TestOpenRouterKeyAsync(string apiKey, CancellationToken ct = default);
    Task<ApiConnectionCheckResult> TestGroqKeyAsync(string apiKey, CancellationToken ct = default);
}
