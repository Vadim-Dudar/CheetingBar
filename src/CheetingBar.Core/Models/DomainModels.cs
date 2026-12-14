using System.Text.Json.Serialization;

namespace CheetingBar.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SpeakerChannel
{
    Teacher,
    User
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AnswerMode
{
    Short,
    Detailed,
    Code
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum LlmProvider
{
    Groq,
    OpenRouter
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SttProvider
{
    Groq,
    OpenRouter
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReasoningEffortLevel
{
    Auto,
    None,
    Low,
    Medium,
    High
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum BridgeConnectionState
{
    Disconnected,
    Ready,
    Streaming,
    Error
}

public sealed record TranscriptEntry(
    long Id,
    DateTimeOffset TimestampUtc,
    SpeakerChannel Channel,
    string Text)
{
    public string SpeakerLabel => Channel == SpeakerChannel.Teacher ? "[Викладач]" : "[Я]";
}

public sealed record AudioDeviceInfo(
    string Id,
    string Name,
    bool IsDefault);

public sealed record OpenRouterModelInfo(
    string Id,
    string Name,
    bool IsFree,
    bool SupportsReasoning,
    bool SupportsAudioInput,
    bool IsTranscriptionEndpoint,
    int ContextLength = 0,
    decimal PromptPricePerMillion = 0m,
    decimal CompletionPricePerMillion = 0m,
    bool SupportsTextInput = true,
    bool SupportsTextOutput = true,
    bool HasNonTextOutputModality = false,
    bool SupportsVision = false)
{
    public string DisplayLabel
    {
        get
        {
            var freeTag = IsFree ? "[FREE] " : string.Empty;
            var visionTag = SupportsVision ? "[Vision] " : string.Empty;
            var reasoningTag = SupportsReasoning ? "[Reasoning] " : string.Empty;
            var endpointTag = IsTranscriptionEndpoint ? "[STT] " : (SupportsAudioInput ? "[Audio] " : string.Empty);
            var cleanName = string.IsNullOrWhiteSpace(Name) ? Id : Name.Trim();
            return string.Equals(cleanName, Id, StringComparison.OrdinalIgnoreCase)
                ? $"{freeTag}{visionTag}{reasoningTag}{endpointTag}{Id}"
                : $"{freeTag}{visionTag}{reasoningTag}{endpointTag}{cleanName} ({Id})";
        }
    }
}

public sealed record OpenRouterCatalogSnapshot(
    IReadOnlyList<OpenRouterModelInfo> LlmModels,
    IReadOnlyList<OpenRouterModelInfo> SttModels,
    DateTimeOffset FetchedAtUtc,
    bool IsFromFallback = false);

public sealed record GroqModelInfo(
    string Id,
    string OwnedBy,
    int ContextWindow,
    bool SupportsReasoning = false,
    bool SupportsVision = false)
{
    public string DisplayLabel
    {
        get
        {
            var visionTag = SupportsVision ? "[Vision] " : string.Empty;
            var reasoningTag = SupportsReasoning ? "[Reasoning] " : string.Empty;
            var ctx = ContextWindow > 0 ? $" · {ContextWindow / 1000}k" : string.Empty;
            var owner = string.IsNullOrWhiteSpace(OwnedBy) ? string.Empty : $" ({OwnedBy})";
            return $"{visionTag}{reasoningTag}{Id}{owner}{ctx}";
        }
    }
}

public sealed record CapturedScreenImage(
    byte[] JpegBytes,
    int Width,
    int Height,
    string MimeType = "image/jpeg");

public sealed record ApiConnectionCheckResult(
    bool IsValid,
    string Summary,
    string? Details = null);

public sealed record BridgeStatus(
    BridgeConnectionState State,
    bool IsConnected,
    string? ActiveModel,
    bool Busy,
    string Message)
{
    public static BridgeStatus Initial => new(
        BridgeConnectionState.Disconnected,
        IsConnected: false,
        ActiveModel: null,
        Busy: false,
        Message: "Потрібен Groq або OpenRouter API Key");
}

public sealed record AnswerStreamUpdate(
    string RequestId,
    string FullText,
    bool IsFinal,
    long ElapsedMs = 0);

public sealed class HotkeySettings
{
    public string Ask { get; set; } = "NumPad5";
    public string ToggleVisibility { get; set; } = "NumPad0";
    public string ToggleClickThrough { get; set; } = "NumPadDecimal";
    public string CycleMode { get; set; } = "NumPad6";
    public string NewChat { get; set; } = "NumPadMultiply";
    public string TogglePause { get; set; } = "NumPad4";
    public string ScrollUp { get; set; } = "NumPad8";
    public string ScrollDown { get; set; } = "NumPad2";

    public static HotkeySettings CreateNumpadPreset() => new();

    public bool IsLegacyAltDefaults() =>
        string.Equals(Ask, "Alt+Q", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(ToggleVisibility, "Alt+H", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(ToggleClickThrough, "Alt+T", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(CycleMode, "Alt+M", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(NewChat, "Alt+N", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(TogglePause, "Alt+P", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(ScrollUp, "Alt+Up", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(ScrollDown, "Alt+Down", StringComparison.OrdinalIgnoreCase);

    public HotkeySettings Clone() => new()
    {
        Ask = Ask,
        ToggleVisibility = ToggleVisibility,
        ToggleClickThrough = ToggleClickThrough,
        CycleMode = CycleMode,
        NewChat = NewChat,
        TogglePause = TogglePause,
        ScrollUp = ScrollUp,
        ScrollDown = ScrollDown
    };
}

public sealed class AppSettings
{
    public const string DefaultGroqLlmModel = "llama-3.3-70b-versatile";
    public const string DefaultOpenRouterLlmModel = "openrouter/free";
    public const string DefaultGroqSttModel = "whisper-large-v3";
    public const string DefaultOpenRouterSttModel = "nvidia/nemotron-3-nano-omni-30b-a3b-reasoning:free";
    public const string DefaultSttLanguage = "uk";
    public const string EnglishSttLanguage = "en";

    public string? LoopbackDeviceId { get; set; }
    public string? MicrophoneDeviceId { get; set; }
    public bool CaptureSystemAudio { get; set; } = true;
    public bool CaptureMicrophone { get; set; } = true;
    public bool SuppressMicDuringSystemAudio { get; set; } = true;

    public LlmProvider Provider { get; set; } = LlmProvider.Groq;

    // Groq LLM Settings (ultra-fast LPU)
    public string GroqLlmModel { get; set; } = DefaultGroqLlmModel;
    public ReasoningEffortLevel GroqReasoningEffort { get; set; } = ReasoningEffortLevel.None;

    // OpenRouter LLM Settings
    public string OpenRouterApiKey { get; set; } = string.Empty;
    public string OpenRouterLlmModel { get; set; } = DefaultOpenRouterLlmModel;
    public ReasoningEffortLevel OpenRouterReasoningEffort { get; set; } = ReasoningEffortLevel.Auto;

    // Cloud STT Settings (Groq Whisper / OpenRouter Audio)
    public SttProvider SttProvider { get; set; } = SttProvider.Groq;
    public string GroqApiKey { get; set; } = string.Empty;
    public string GroqSttModel { get; set; } = DefaultGroqSttModel;
    public string OpenRouterSttModel { get; set; } = DefaultOpenRouterSttModel;
    public bool OpenRouterSttUsesTranscriptionEndpoint { get; set; } = false;
    public string SttLanguage { get; set; } = DefaultSttLanguage;
    public string SttCustomTerms { get; set; } = string.Empty;

    /// <summary>
    /// Restricts speech recognition strictly to Ukrainian (with English terms/abbreviations) or English.
    /// Any empty, auto-detect, or unsupported legacy value maps to "uk".
    /// </summary>
    public static string NormalizeSttLanguage(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return DefaultSttLanguage;
        }

        var normalized = value.Trim().ToLowerInvariant();
        if (normalized is EnglishSttLanguage or "english" ||
            normalized.StartsWith("en-", StringComparison.Ordinal) ||
            normalized.StartsWith("en_", StringComparison.Ordinal))
        {
            return EnglishSttLanguage;
        }

        return DefaultSttLanguage;
    }

    // Overlay & Teleprompter Appearance
    public double OverlayOpacity { get; set; } = 0.88;
    public double OverlayFontSize { get; set; } = 15.0;
    public double OverlayWidthPercent { get; set; } = 0.34;
    public double OverlayHeightPx { get; set; } = 390.0;
    public bool StartClickThrough { get; set; } = false;
    public AnswerMode DefaultAnswerMode { get; set; } = AnswerMode.Short;
    public bool CaptureScreenInCodeMode { get; set; } = true;

    // Exam Preparation Context
    public string SessionContext { get; set; } = string.Empty;
    public string PrepExpectedQuestions { get; set; } = string.Empty;
    public string PrepTeacherPreferences { get; set; } = string.Empty;

    public HotkeySettings Hotkeys { get; set; } = new();

    [JsonIgnore]
    public bool HasPrepContext =>
        !string.IsNullOrWhiteSpace(SessionContext) ||
        !string.IsNullOrWhiteSpace(PrepExpectedQuestions) ||
        !string.IsNullOrWhiteSpace(PrepTeacherPreferences);

    [JsonIgnore]
    public bool HasActiveSttKey => SttProvider switch
    {
        SttProvider.Groq => !string.IsNullOrWhiteSpace(GroqApiKey),
        SttProvider.OpenRouter => !string.IsNullOrWhiteSpace(OpenRouterApiKey),
        _ => false
    };

    [JsonIgnore]
    public bool HasActiveLlmReadyConfig => Provider switch
    {
        LlmProvider.Groq => !string.IsNullOrWhiteSpace(GroqApiKey),
        LlmProvider.OpenRouter => !string.IsNullOrWhiteSpace(OpenRouterApiKey),
        _ => false
    };

    public AppSettings Clone() => new()
    {
        LoopbackDeviceId = LoopbackDeviceId,
        MicrophoneDeviceId = MicrophoneDeviceId,
        CaptureSystemAudio = CaptureSystemAudio,
        CaptureMicrophone = CaptureMicrophone,
        SuppressMicDuringSystemAudio = SuppressMicDuringSystemAudio,
        Provider = Provider,
        GroqLlmModel = GroqLlmModel,
        GroqReasoningEffort = GroqReasoningEffort,
        OpenRouterApiKey = OpenRouterApiKey,
        OpenRouterLlmModel = OpenRouterLlmModel,
        OpenRouterReasoningEffort = OpenRouterReasoningEffort,
        SttProvider = SttProvider,
        GroqApiKey = GroqApiKey,
        GroqSttModel = GroqSttModel,
        OpenRouterSttModel = OpenRouterSttModel,
        OpenRouterSttUsesTranscriptionEndpoint = OpenRouterSttUsesTranscriptionEndpoint,
        SttLanguage = SttLanguage,
        SttCustomTerms = SttCustomTerms,
        OverlayOpacity = OverlayOpacity,
        OverlayFontSize = OverlayFontSize,
        OverlayWidthPercent = OverlayWidthPercent,
        OverlayHeightPx = OverlayHeightPx,
        StartClickThrough = StartClickThrough,
        DefaultAnswerMode = DefaultAnswerMode,
        CaptureScreenInCodeMode = CaptureScreenInCodeMode,
        SessionContext = SessionContext,
        PrepExpectedQuestions = PrepExpectedQuestions,
        PrepTeacherPreferences = PrepTeacherPreferences,
        Hotkeys = Hotkeys.Clone()
    };
}

public sealed record VoicePrepTurn(string Role, string Text);

public sealed record VoicePrepSynthesis(
    string SessionContext,
    string PrepExpectedQuestions,
    string PrepTeacherPreferences,
    string SttCustomTerms);

public sealed record VoicePrepStepResult(
    bool IsComplete,
    string? NextQuestion,
    int QuestionNumber,
    int MaxQuestions,
    VoicePrepSynthesis? Synthesis,
    string? AssistantMessage = null);
