using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;
using CheetingBar.App.Services;
using CheetingBar.Core.Interfaces;
using CheetingBar.Core.Models;
using Color = System.Windows.Media.Color;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace CheetingBar.App.ViewModels;

public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Predicate<object?>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute is null ? null : _ => canExecute())
    {
    }

    public RelayCommand(Action<object?> execute, Predicate<object?>? canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter) => _execute(parameter);

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class AsyncRelayCommand : ICommand
{
    private readonly Func<object?, Task> _execute;
    private readonly Predicate<object?>? _canExecute;
    private readonly Action<Exception>? _onError;
    private int _isExecuting;

    public AsyncRelayCommand(
        Func<Task> execute,
        Func<bool>? canExecute = null,
        Action<Exception>? onError = null)
        : this(_ => execute(), canExecute is null ? null : _ => canExecute(), onError)
    {
    }

    public AsyncRelayCommand(
        Func<object?, Task> execute,
        Predicate<object?>? canExecute = null,
        Action<Exception>? onError = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
        _onError = onError;
    }

    public event EventHandler? CanExecuteChanged;

    public bool IsExecuting => Volatile.Read(ref _isExecuting) == 1;

    public bool CanExecute(object? parameter) =>
        !IsExecuting && (_canExecute?.Invoke(parameter) ?? true);

    public async void Execute(object? parameter)
    {
        if (Interlocked.Exchange(ref _isExecuting, 1) == 1)
        {
            return;
        }

        RaiseCanExecuteChanged();
        try
        {
            await _execute(parameter);
        }
        catch (OperationCanceledException)
        {
            // Ignore expected cancellations.
        }
        catch (Exception ex)
        {
            _onError?.Invoke(ex);
        }
        finally
        {
            Interlocked.Exchange(ref _isExecuting, 0);
            RaiseCanExecuteChanged();
        }
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private static readonly Color ReadyColor = Color.FromRgb(0x22, 0xC5, 0x5E);
    private static readonly Color StreamingColor = Color.FromRgb(0x06, 0xB6, 0xD4);
    private static readonly Color WaitingColor = Color.FromRgb(0xF5, 0x9E, 0x0B);
    private static readonly Color ErrorColor = Color.FromRgb(0xEF, 0x44, 0x44);

    private static readonly SolidColorBrush TeacherSpeakerBrush = Freeze(Color.FromRgb(0x7D, 0xD3, 0xFC));
    private static readonly SolidColorBrush UserSpeakerBrush = Freeze(Color.FromRgb(0x6E, 0xE7, 0xB7));
    private static readonly SolidColorBrush MutedSpeakerBrush = Freeze(Color.FromRgb(0x94, 0xA3, 0xB8));

    private readonly IAssistantOrchestrator _orchestrator;
    private readonly Dispatcher _dispatcher;
    private bool _showingWelcomeGuide = true;
    private bool _disposed;

    private string _answerMarkdown = string.Empty;
    private string _latestTranscriptLine = "Очікування мовлення...";
    private SpeakerChannel? _latestTranscriptChannel;
    private string _previousTranscriptLine = string.Empty;
    private SpeakerChannel? _previousTranscriptChannel;
    private AnswerMode _currentMode = AnswerMode.Short;
    private LlmProvider _currentProvider = LlmProvider.Groq;
    private bool _isPaused;
    private bool _isMicEnabled = true;
    private bool _isClickThrough;
    private bool _isStreaming;
    private double _overlayOpacity = 0.88;
    private double _overlayFontSize = 15.0;
    private string _bridgeStatusText = "Встав Groq або OpenRouter Key у ⚙";
    private Color _bridgeStatusColor = WaitingColor;
    private SolidColorBrush _bridgeStatusBrush = Freeze(WaitingColor);
    private string _audioStatusText = "Запуск STT...";
    private string _errorBannerText = string.Empty;
    private bool _hasErrorBanner;
    private string _askHotkeyHint = "NumPad5";
    private bool _isPrepPanelOpen;
    private bool _hasPrepContext;
    private string _prepSessionContextDraft = string.Empty;
    private string _prepExpectedQuestionsDraft = string.Empty;
    private string _prepTeacherPreferencesDraft = string.Empty;
    private string _prepSttCustomTermsDraft = string.Empty;

    public MainViewModel(IAssistantOrchestrator orchestrator, Dispatcher dispatcher)
    {
        _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        AskNowCommand = new AsyncRelayCommand(ExecuteAskNowAsync, onError: ex => ShowError(ex.Message));
        NewChatCommand = new AsyncRelayCommand(ExecuteNewChatAsync, onError: ex => ShowError(ex.Message));
        ToggleProviderCommand = new AsyncRelayCommand(ExecuteToggleProviderAsync, onError: ex => ShowError(ex.Message));
        TogglePrepPanelCommand = new RelayCommand(ExecuteTogglePrepPanel);
        OpenVoicePrepCommand = new RelayCommand(() => OpenVoicePrepRequested?.Invoke());
        SavePrepCommand = new AsyncRelayCommand(ExecuteSavePrepAsync, onError: ex => ShowError(ex.Message));
        CancelPrepCommand = new RelayCommand(ExecuteCancelPrep);
        ClearPrepDraftCommand = new RelayCommand(ExecuteClearPrepDraft);
        TogglePauseCommand = new RelayCommand(ExecuteTogglePause);
        ToggleMicCommand = new RelayCommand(ExecuteToggleMic);
        ToggleClickThroughCommand = new RelayCommand(ToggleClickThrough);
        SetModeCommand = new RelayCommand(ExecuteSetMode);
        OpenSettingsCommand = new RelayCommand(() => OpenSettingsRequested?.Invoke());
        OpenAuthorGitHubCommand = new RelayCommand(() => AppLinks.OpenUrl(AppLinks.AuthorGitHubUrl));
        HideOverlayCommand = new RelayCommand(() => HideOverlayRequested?.Invoke());
        DismissErrorCommand = new RelayCommand(ClearError);

        ApplySettingsToUi(_orchestrator.Settings, includeInitialClickThrough: true);
        UpdateBridgeStatus(_orchestrator.BridgeStatus);
        _isPaused = _orchestrator.IsPaused;
        _isMicEnabled = _orchestrator.IsMicrophoneEnabled;
        _isStreaming = _orchestrator.IsStreaming;
        _currentProvider = _orchestrator.CurrentProvider;

        if (!string.IsNullOrWhiteSpace(_orchestrator.ActiveBackend))
        {
            _audioStatusText = _orchestrator.ActiveBackend;
        }

        _answerMarkdown = BuildWelcomeGuide(_orchestrator.Settings, _currentProvider);

        _orchestrator.TranscriptAdded += OnTranscriptAdded;
        _orchestrator.AnswerUpdated += OnAnswerUpdated;
        _orchestrator.BridgeStatusChanged += OnBridgeStatusChanged;
        _orchestrator.AudioStatusChanged += OnAudioStatusChanged;
        _orchestrator.ErrorOccurred += OnErrorOccurred;
        _orchestrator.ModeChanged += OnModeChanged;
        _orchestrator.ProviderChanged += OnProviderChanged;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event Action? OpenSettingsRequested;

    public event Action? OpenVoicePrepRequested;

    public event Action? PrepPanelOpened;

    public event Action? HideOverlayRequested;

    public event Action<bool>? ClickThroughChanged;

    public event Action<bool>? PauseStateChanged;

    public event Action<LlmProvider>? ProviderChanged;

    public AsyncRelayCommand AskNowCommand { get; }

    public AsyncRelayCommand NewChatCommand { get; }

    public AsyncRelayCommand ToggleProviderCommand { get; }

    public RelayCommand TogglePrepPanelCommand { get; }

    public RelayCommand OpenVoicePrepCommand { get; }

    public AsyncRelayCommand SavePrepCommand { get; }

    public RelayCommand CancelPrepCommand { get; }

    public RelayCommand ClearPrepDraftCommand { get; }

    public RelayCommand TogglePauseCommand { get; }

    public RelayCommand ToggleMicCommand { get; }

    public RelayCommand ToggleClickThroughCommand { get; }

    public RelayCommand SetModeCommand { get; }

    public RelayCommand OpenSettingsCommand { get; }

    public RelayCommand OpenAuthorGitHubCommand { get; }

    public RelayCommand HideOverlayCommand { get; }

    public RelayCommand DismissErrorCommand { get; }

    public string AnswerMarkdown
    {
        get => _answerMarkdown;
        private set => SetProperty(ref _answerMarkdown, value);
    }

    public string LatestTranscriptLine
    {
        get => _latestTranscriptLine;
        private set => SetProperty(ref _latestTranscriptLine, value);
    }

    public SolidColorBrush LatestTranscriptBrush => _latestTranscriptChannel switch
    {
        SpeakerChannel.Teacher => TeacherSpeakerBrush,
        SpeakerChannel.User => UserSpeakerBrush,
        _ => MutedSpeakerBrush
    };

    public string PreviousTranscriptLine
    {
        get => _previousTranscriptLine;
        private set
        {
            if (SetProperty(ref _previousTranscriptLine, value))
            {
                OnPropertyChanged(nameof(HasPreviousTranscript));
            }
        }
    }

    public bool HasPreviousTranscript => !string.IsNullOrWhiteSpace(_previousTranscriptLine);

    public SolidColorBrush PreviousTranscriptBrush => _previousTranscriptChannel switch
    {
        SpeakerChannel.Teacher => TeacherSpeakerBrush,
        SpeakerChannel.User => UserSpeakerBrush,
        _ => MutedSpeakerBrush
    };

    public string SttLanguageBadge =>
        string.Equals(
            AppSettings.NormalizeSttLanguage(_orchestrator.Settings.SttLanguage),
            AppSettings.EnglishSttLanguage,
            StringComparison.OrdinalIgnoreCase)
            ? "EN"
            : "UK/EN";

    public string SttLanguageTooltip =>
        string.Equals(
            AppSettings.NormalizeSttLanguage(_orchestrator.Settings.SttLanguage),
            AppSettings.EnglishSttLanguage,
            StringComparison.OrdinalIgnoreCase)
            ? "Розпізнавання мовлення: лише English (en). Інші мови заблоковано."
            : "Розпізнавання мовлення: Українська + English слова й абревіатури (uk). Інші мови заблоковано.";

    public AnswerMode CurrentMode
    {
        get => _currentMode;
        private set
        {
            if (SetProperty(ref _currentMode, value))
            {
                OnPropertyChanged(nameof(IsShortMode));
                OnPropertyChanged(nameof(IsDetailedMode));
                OnPropertyChanged(nameof(IsCodeMode));
            }
        }
    }

    public bool IsShortMode => _currentMode == AnswerMode.Short;

    public bool IsDetailedMode => _currentMode == AnswerMode.Detailed;

    public bool IsCodeMode => _currentMode == AnswerMode.Code;

    public LlmProvider CurrentProvider
    {
        get => _currentProvider;
        private set
        {
            if (SetProperty(ref _currentProvider, value))
            {
                OnPropertyChanged(nameof(IsGroqProvider));
                OnPropertyChanged(nameof(IsOpenRouterProvider));
                OnPropertyChanged(nameof(ProviderBadgeLabel));
                OnPropertyChanged(nameof(ProviderTooltip));
                OnPropertyChanged(nameof(AskButtonTooltip));
                ProviderChanged?.Invoke(value);
            }
        }
    }

    public bool IsGroqProvider => _currentProvider == LlmProvider.Groq;

    public bool IsOpenRouterProvider => _currentProvider == LlmProvider.OpenRouter;

    public string ProviderBadgeLabel => _currentProvider switch
    {
        LlmProvider.Groq => "Groq ⚡",
        _ => "OpenRouter"
    };

    public string ProviderTooltip => _currentProvider switch
    {
        LlmProvider.Groq =>
            $"LLM: Groq LPU ({_orchestrator.Settings.GroqLlmModel} · reasoning: {_orchestrator.Settings.GroqReasoningEffort}) | STT: {FormatSttSummary(_orchestrator.Settings)}. Клік — перемкнути на OpenRouter",
        _ =>
            $"LLM: OpenRouter ({_orchestrator.Settings.OpenRouterLlmModel} · reasoning: {_orchestrator.Settings.OpenRouterReasoningEffort}) | STT: {FormatSttSummary(_orchestrator.Settings)}. Клік — перемкнути на Groq ⚡ ({_orchestrator.Settings.GroqLlmModel})"
    };

    public string AskButtonTooltip => _currentProvider switch
    {
        LlmProvider.Groq => $"Надіслати нові репліки в Groq ⚡ ({AskHotkeyHint})",
        _ => $"Надіслати нові репліки в OpenRouter ({AskHotkeyHint})"
    };

    public bool IsPaused
    {
        get => _isPaused;
        private set
        {
            if (SetProperty(ref _isPaused, value))
            {
                OnPropertyChanged(nameof(PauseGlyph));
                OnPropertyChanged(nameof(PauseTooltip));
                PauseStateChanged?.Invoke(value);
            }
        }
    }

    public string PauseGlyph => _isPaused ? "▶" : "⏸";

    public string PauseTooltip => _isPaused
        ? $"Продовжити прослуховування ({_orchestrator.Settings.Hotkeys.TogglePause})"
        : $"Пауза прослуховування ({_orchestrator.Settings.Hotkeys.TogglePause})";

    public bool IsMicEnabled
    {
        get => _isMicEnabled;
        private set
        {
            if (SetProperty(ref _isMicEnabled, value))
            {
                OnPropertyChanged(nameof(MicGlyph));
                OnPropertyChanged(nameof(MicTooltip));
            }
        }
    }

    public string MicGlyph => _isMicEnabled ? "🎤" : "🔇";

    public string MicTooltip => _isMicEnabled
        ? "Мікрофон [Я] увімкнено (анти-ехо активне). Клік — режим «Тільки викладач із динаміків»"
        : "Мікрофон [Я] вимкнено (слухаємо тільки викладача з динаміків). Клік — увімкнути мікрофон";

    public bool IsClickThrough
    {
        get => _isClickThrough;
        private set
        {
            if (SetProperty(ref _isClickThrough, value))
            {
                OnPropertyChanged(nameof(ClickThroughGlyph));
                OnPropertyChanged(nameof(ClickThroughTooltip));
                ClickThroughChanged?.Invoke(value);
            }
        }
    }

    public string ClickThroughGlyph => _isClickThrough ? "🔒" : "👆";

    public string ClickThroughTooltip => _isClickThrough
        ? $"Click-Through увімкнено — вимкнути: {_orchestrator.Settings.Hotkeys.ToggleClickThrough}"
        : $"Увімкнути Click-Through ({_orchestrator.Settings.Hotkeys.ToggleClickThrough})";

    public bool IsStreaming
    {
        get => _isStreaming;
        private set
        {
            if (SetProperty(ref _isStreaming, value))
            {
                OnPropertyChanged(nameof(AskButtonLabel));
            }
        }
    }

    public string AskButtonLabel => _isStreaming ? "⏳ Стрім..." : "⚡ Відповісти";

    public double OverlayOpacity
    {
        get => _overlayOpacity;
        private set => SetProperty(ref _overlayOpacity, Math.Clamp(value, 0.40, 1.0));
    }

    public double OverlayFontSize
    {
        get => _overlayFontSize;
        private set => SetProperty(ref _overlayFontSize, Math.Clamp(value, 12.0, 24.0));
    }

    public string BridgeStatusText
    {
        get => _bridgeStatusText;
        private set => SetProperty(ref _bridgeStatusText, value);
    }

    public Color BridgeStatusColor
    {
        get => _bridgeStatusColor;
        private set
        {
            if (SetProperty(ref _bridgeStatusColor, value))
            {
                _bridgeStatusBrush = Freeze(value);
                OnPropertyChanged(nameof(BridgeStatusBrush));
            }
        }
    }

    public SolidColorBrush BridgeStatusBrush => _bridgeStatusBrush;

    public string AudioStatusText
    {
        get => _audioStatusText;
        private set => SetProperty(ref _audioStatusText, value);
    }

    public string ErrorBannerText
    {
        get => _errorBannerText;
        private set => SetProperty(ref _errorBannerText, value);
    }

    public bool HasErrorBanner
    {
        get => _hasErrorBanner;
        private set => SetProperty(ref _hasErrorBanner, value);
    }

    public string AskHotkeyHint
    {
        get => _askHotkeyHint;
        private set
        {
            if (SetProperty(ref _askHotkeyHint, value))
            {
                OnPropertyChanged(nameof(AskButtonTooltip));
            }
        }
    }

    public bool IsPrepPanelOpen
    {
        get => _isPrepPanelOpen;
        private set
        {
            if (SetProperty(ref _isPrepPanelOpen, value))
            {
                OnPropertyChanged(nameof(ShowWelcomeAttributionBar));
            }
        }
    }

    public bool ShowWelcomeAttributionBar => _showingWelcomeGuide && !_isPrepPanelOpen;

    public bool HasPrepContext
    {
        get => _hasPrepContext;
        private set
        {
            if (SetProperty(ref _hasPrepContext, value))
            {
                OnPropertyChanged(nameof(PrepButtonTooltip));
            }
        }
    }

    public string PrepButtonTooltip => _hasPrepContext
        ? "Підготовка активна — клік, щоб переглянути або змінити опис, питання й стиль викладача"
        : "Підготовка до здачі — встав опис роботи, можливі питання та вимоги викладача";

    public string PrepSessionContextDraft
    {
        get => _prepSessionContextDraft;
        set => SetProperty(ref _prepSessionContextDraft, value ?? string.Empty);
    }

    public string PrepExpectedQuestionsDraft
    {
        get => _prepExpectedQuestionsDraft;
        set => SetProperty(ref _prepExpectedQuestionsDraft, value ?? string.Empty);
    }

    public string PrepTeacherPreferencesDraft
    {
        get => _prepTeacherPreferencesDraft;
        set => SetProperty(ref _prepTeacherPreferencesDraft, value ?? string.Empty);
    }

    public string PrepSttCustomTermsDraft
    {
        get => _prepSttCustomTermsDraft;
        set => SetProperty(ref _prepSttCustomTermsDraft, value ?? string.Empty);
    }

    public void ApplyVoicePrepSynthesis(VoicePrepSynthesis synthesis)
    {
        ArgumentNullException.ThrowIfNull(synthesis);

        RunOnUi(() =>
        {
            PrepSessionContextDraft = synthesis.SessionContext ?? string.Empty;
            PrepExpectedQuestionsDraft = synthesis.PrepExpectedQuestions ?? string.Empty;
            PrepTeacherPreferencesDraft = synthesis.PrepTeacherPreferences ?? string.Empty;
            PrepSttCustomTermsDraft = synthesis.SttCustomTerms ?? string.Empty;
        });
    }

    public void OpenPrepPanel()
    {
        RunOnUi(() =>
        {
            if (IsClickThrough)
            {
                IsClickThrough = false;
            }

            LoadPrepDraftsFromSettings(_orchestrator.Settings);
            IsPrepPanelOpen = true;
            PrepPanelOpened?.Invoke();
        });
    }

    public void AppendImportedPrepText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        RunOnUi(() =>
        {
            var trimmed = text.Trim();
            PrepSessionContextDraft = string.IsNullOrWhiteSpace(PrepSessionContextDraft)
                ? trimmed
                : $"{PrepSessionContextDraft.TrimEnd()}\n\n{trimmed}";
        });
    }

    public void ApplySettingsToUi(AppSettings settings, bool includeInitialClickThrough = false)
    {
        ArgumentNullException.ThrowIfNull(settings);

        RunOnUi(() =>
        {
            OverlayOpacity = settings.OverlayOpacity;
            OverlayFontSize = settings.OverlayFontSize;
            AskHotkeyHint = string.IsNullOrWhiteSpace(settings.Hotkeys.Ask)
                ? "Відповісти"
                : settings.Hotkeys.Ask;
            CurrentMode = _orchestrator.CurrentMode;
            CurrentProvider = _orchestrator.CurrentProvider;
            IsMicEnabled = settings.CaptureMicrophone;
            HasPrepContext = settings.HasPrepContext;

            if (!IsPrepPanelOpen)
            {
                LoadPrepDraftsFromSettings(settings);
            }

            if (includeInitialClickThrough)
            {
                IsClickThrough = settings.StartClickThrough;
            }

            OnPropertyChanged(nameof(PauseTooltip));
            OnPropertyChanged(nameof(ClickThroughTooltip));
            OnPropertyChanged(nameof(ProviderTooltip));
            OnPropertyChanged(nameof(AskButtonTooltip));
            OnPropertyChanged(nameof(PrepButtonTooltip));
            OnPropertyChanged(nameof(SttLanguageBadge));
            OnPropertyChanged(nameof(SttLanguageTooltip));

            if (_showingWelcomeGuide)
            {
                AnswerMarkdown = BuildWelcomeGuide(settings, _currentProvider);
            }
        });
    }

    public void ToggleClickThrough()
    {
        RunOnUi(() => IsClickThrough = !IsClickThrough);
    }

    public void SetClickThrough(bool enabled)
    {
        RunOnUi(() => IsClickThrough = enabled);
    }

    public void CycleMode()
    {
        var next = _orchestrator.CycleMode();
        RunOnUi(() => CurrentMode = next);
    }

    public void ShowError(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        RunOnUi(() =>
        {
            ErrorBannerText = message.Trim();
            HasErrorBanner = true;
        });
    }

    public void ClearError()
    {
        RunOnUi(() =>
        {
            ErrorBannerText = string.Empty;
            HasErrorBanner = false;
        });
    }

    private async Task ExecuteAskNowAsync()
    {
        ClearError();
        RunOnUi(() =>
        {
            IsPrepPanelOpen = false;
            IsStreaming = true;
        });
        try
        {
            await _orchestrator.AskNowAsync();
        }
        finally
        {
            if (!_orchestrator.IsStreaming)
            {
                RunOnUi(() => IsStreaming = false);
            }
        }
    }

    private async Task ExecuteToggleProviderAsync()
    {
        ClearError();
        var next = _currentProvider == LlmProvider.Groq
            ? LlmProvider.OpenRouter
            : LlmProvider.Groq;
        try
        {
            await _orchestrator.SwitchProviderAsync(next);
        }
        catch (Exception ex)
        {
            ShowError($"Не вдалося перемкнути провайдера: {ex.Message}");
        }
    }

    private void ExecuteTogglePrepPanel()
    {
        if (IsPrepPanelOpen)
        {
            ExecuteCancelPrep();
        }
        else
        {
            OpenPrepPanel();
        }
    }

    private async Task ExecuteSavePrepAsync()
    {
        ClearError();
        var updated = _orchestrator.Settings.Clone();
        updated.SessionContext = PrepSessionContextDraft.Trim();
        updated.PrepExpectedQuestions = PrepExpectedQuestionsDraft.Trim();
        updated.PrepTeacherPreferences = PrepTeacherPreferencesDraft.Trim();
        updated.SttCustomTerms = PrepSttCustomTermsDraft.Trim();

        try
        {
            await _orchestrator.UpdateSettingsAsync(updated);
        }
        catch (Exception ex)
        {
            ShowError($"Не вдалося зберегти підготовку: {ex.Message}");
            return;
        }

        RunOnUi(() =>
        {
            HasPrepContext = _orchestrator.Settings.HasPrepContext;
            IsPrepPanelOpen = false;
            if (_showingWelcomeGuide)
            {
                AnswerMarkdown = BuildWelcomeGuide(_orchestrator.Settings, _currentProvider);
            }
        });
    }

    private void ExecuteCancelPrep()
    {
        RunOnUi(() =>
        {
            LoadPrepDraftsFromSettings(_orchestrator.Settings);
            IsPrepPanelOpen = false;
        });
    }

    private void ExecuteClearPrepDraft()
    {
        RunOnUi(() =>
        {
            PrepSessionContextDraft = string.Empty;
            PrepExpectedQuestionsDraft = string.Empty;
            PrepTeacherPreferencesDraft = string.Empty;
            PrepSttCustomTermsDraft = string.Empty;
        });
    }

    private void LoadPrepDraftsFromSettings(AppSettings settings)
    {
        PrepSessionContextDraft = settings.SessionContext ?? string.Empty;
        PrepExpectedQuestionsDraft = settings.PrepExpectedQuestions ?? string.Empty;
        PrepTeacherPreferencesDraft = settings.PrepTeacherPreferences ?? string.Empty;
        PrepSttCustomTermsDraft = settings.SttCustomTerms ?? string.Empty;
    }

    private async Task ExecuteNewChatAsync()
    {
        ClearError();
        RunOnUi(() => IsPrepPanelOpen = false);
        await _orchestrator.StartNewChatAsync();

        RunOnUi(() =>
        {
            SetShowingWelcomeGuide(false);
            _previousTranscriptChannel = null;
            PreviousTranscriptLine = string.Empty;
            OnPropertyChanged(nameof(PreviousTranscriptBrush));

            _latestTranscriptChannel = null;
            LatestTranscriptLine = "Очікування мовлення...";
            OnPropertyChanged(nameof(LatestTranscriptBrush));

            IsStreaming = false;
            var askKey = string.IsNullOrWhiteSpace(_orchestrator.Settings.Hotkeys.Ask)
                ? "NumPad5"
                : _orchestrator.Settings.Hotkeys.Ask;

            AnswerMarkdown =
                $"### Новий чат готовий\n\nКонтекст очищено. Слухаю аудіо — натисни `{askKey}`, коли пролунає питання.";
        });
    }

    private void ExecuteTogglePause()
    {
        _orchestrator.TogglePause();
        RunOnUi(() =>
        {
            IsPaused = _orchestrator.IsPaused;
            if (IsPaused)
            {
                AudioStatusText = "Пауза";
            }
            else if (!string.IsNullOrWhiteSpace(_orchestrator.ActiveBackend))
            {
                AudioStatusText = _orchestrator.ActiveBackend;
            }
        });
    }

    private void ExecuteToggleMic()
    {
        var enabled = _orchestrator.ToggleMicrophone();
        RunOnUi(() => IsMicEnabled = enabled);
    }

    private void ExecuteSetMode(object? parameter)
    {
        AnswerMode? targetMode = parameter switch
        {
            AnswerMode m => m,
            string s when Enum.TryParse<AnswerMode>(s, ignoreCase: true, out var parsed) => parsed,
            _ => null
        };

        if (targetMode is null)
        {
            return;
        }

        _orchestrator.CurrentMode = targetMode.Value;
        RunOnUi(() => CurrentMode = targetMode.Value);
    }

    private void OnTranscriptAdded(TranscriptEntry entry)
    {
        RunOnUi(() =>
        {
            if (_latestTranscriptChannel is not null)
            {
                _previousTranscriptChannel = _latestTranscriptChannel;
                PreviousTranscriptLine = _latestTranscriptLine;
                OnPropertyChanged(nameof(PreviousTranscriptBrush));
            }

            _latestTranscriptChannel = entry.Channel;
            LatestTranscriptLine = $"{entry.SpeakerLabel}: {entry.Text}";
            OnPropertyChanged(nameof(LatestTranscriptBrush));
        });
    }

    private void OnAnswerUpdated(AnswerStreamUpdate update)
    {
        RunOnUi(() =>
        {
            SetShowingWelcomeGuide(false);
            AnswerMarkdown = update.FullText;
            IsStreaming = !update.IsFinal;
        });
    }

    private void SetShowingWelcomeGuide(bool value)
    {
        if (_showingWelcomeGuide == value)
        {
            return;
        }

        _showingWelcomeGuide = value;
        OnPropertyChanged(nameof(ShowWelcomeAttributionBar));
    }

    private void OnBridgeStatusChanged(BridgeStatus status)
    {
        RunOnUi(() => UpdateBridgeStatus(status));
    }

    private void OnAudioStatusChanged(string statusText)
    {
        RunOnUi(() =>
        {
            AudioStatusText = string.IsNullOrWhiteSpace(statusText) ? "STT" : statusText;
            IsPaused = _orchestrator.IsPaused;
        });
    }

    private void OnErrorOccurred(string errorMessage)
    {
        ShowError(errorMessage);
    }

    private void OnModeChanged(AnswerMode mode)
    {
        RunOnUi(() => CurrentMode = mode);
    }

    private void OnProviderChanged(LlmProvider provider)
    {
        RunOnUi(() =>
        {
            CurrentProvider = provider;
            OnPropertyChanged(nameof(ProviderTooltip));
            OnPropertyChanged(nameof(AskButtonTooltip));
            if (_showingWelcomeGuide)
            {
                AnswerMarkdown = BuildWelcomeGuide(_orchestrator.Settings, provider);
            }
        });
    }

    private void UpdateBridgeStatus(BridgeStatus status)
    {
        var providerLabel = _currentProvider == LlmProvider.Groq ? "Groq" : "OpenRouter";

        BridgeStatusText = string.IsNullOrWhiteSpace(status.Message)
            ? status.State switch
            {
                BridgeConnectionState.Ready => $"Готово ({providerLabel})",
                BridgeConnectionState.Streaming => "Генерація...",
                BridgeConnectionState.Error => $"Помилка {providerLabel}",
                _ => _currentProvider == LlmProvider.Groq
                    ? "Встав Groq Key у ⚙"
                    : "Встав OpenRouter Key у ⚙"
            }
            : status.Message;

        BridgeStatusColor = status.State switch
        {
            BridgeConnectionState.Ready => ReadyColor,
            BridgeConnectionState.Streaming => StreamingColor,
            BridgeConnectionState.Error => ErrorColor,
            _ => WaitingColor
        };

        IsStreaming = status.State == BridgeConnectionState.Streaming || status.Busy;

        if (status.State == BridgeConnectionState.Ready &&
            (_errorBannerText.Contains("OpenRouter", StringComparison.OrdinalIgnoreCase) ||
             _errorBannerText.Contains("Groq", StringComparison.OrdinalIgnoreCase)))
        {
            ClearError();
        }
    }

    private static string FormatSttSummary(AppSettings settings)
    {
        var langTag = string.Equals(
            AppSettings.NormalizeSttLanguage(settings.SttLanguage),
            AppSettings.EnglishSttLanguage,
            StringComparison.OrdinalIgnoreCase)
            ? "EN"
            : "UK/EN";

        return settings.SttProvider == SttProvider.Groq
            ? $"Groq ({settings.GroqSttModel} · {langTag})"
            : $"OpenRouter ({settings.OpenRouterSttModel} · {langTag})";
    }

    private static string BuildWelcomeGuide(AppSettings settings, LlmProvider activeProvider)
    {
        var hotkeys = settings.Hotkeys;
        var ask = Fallback(hotkeys.Ask, "NumPad5");
        var hide = Fallback(hotkeys.ToggleVisibility, "NumPad0");
        var click = Fallback(hotkeys.ToggleClickThrough, "NumPadDecimal");
        var mode = Fallback(hotkeys.CycleMode, "NumPad6");
        var reset = Fallback(hotkeys.NewChat, "NumPadMultiply");
        var pause = Fallback(hotkeys.TogglePause, "NumPad4");
        var up = Fallback(hotkeys.ScrollUp, "NumPad8");
        var down = Fallback(hotkeys.ScrollDown, "NumPad2");

        var needsSetup = !settings.HasActiveLlmReadyConfig || !settings.HasActiveSttKey;

        string setupOrProviderSection;
        if (needsSetup)
        {
            setupOrProviderSection = $"""
                **Швидкий старт за 1 хвилину (безкоштовні API-ключі):**
                1. Натисни **⚙** у правому верхньому куті, щоб відкрити **Налаштування**.
                2. **Найшвидший варіант (1 ключ для всього):** отримай безкоштовний **Groq API Key** на `console.groq.com/keys` — він одночасно живить миттєві відповіді (`llama-3.3-70b-versatile`) і швидкий Whisper Large STT!
                3. **Опційно:** додай **OpenRouter API Key** (`openrouter.ai/keys`) для доступу до сотень інших безкоштовних та платних моделей.
                4. Натисни **Зберегти** — коли індикатор стане **зеленим**, тисни `{ask}`!
                """;
        }
        else if (activeProvider == LlmProvider.Groq)
        {
            setupOrProviderSection = $"""
                **Активна конфігурація (Groq LPU — максимальна швидкість):**
                - **Відповіді (LLM):** Groq ⚡ · `{settings.GroqLlmModel}` · reasoning: `{settings.GroqReasoningEffort}`
                - **Транскрибація (STT):** `{FormatSttSummary(settings)}`
                - Кнопка **Groq ⚡** угорі перемикає між **Groq ⚡** та **OpenRouter**.
                """;
        }
        else
        {
            setupOrProviderSection = $"""
                **Активна конфігурація (OpenRouter Cloud API):**
                - **Відповіді (LLM):** OpenRouter · `{settings.OpenRouterLlmModel}` · reasoning: `{settings.OpenRouterReasoningEffort}` *(sort: latency)*
                - **Транскрибація (STT):** `{FormatSttSummary(settings)}`
                - Кнопка **OpenRouter** угорі перемикає між **Groq ⚡** та **OpenRouter**.
                """;
        }

        var prepLine = settings.HasPrepContext
            ? "📝 **Підготовка активна** — твій опис, шпаргалка й стиль викладача будуть враховані з першого запиту (натисни `📝` угорі, щоб змінити)."
            : "💡 Перед здачею натисни `📝` угорі, щоб вставити опис роботи, можливі питання та вимоги викладача.";

        var title = needsSetup ? "### Ласкаво просимо в CheetingBar" : "### CheetingBar готовий до роботи";

        return $"""
                {title}

                {setupOrProviderSection}

                {prepLine}

                **Керування однією рукою (Numpad — тримай `NumLock` увімкненим):**
                - `{ask}` — **Відповісти зараз** *(центр із тактильною точкою)*
                - `{up}` / `{down}` — **Прокрутка тексту** вгору / вниз без втрати фокусу
                - `{pause}` — **Пауза / Продовжити** прослуховування
                - `{mode}` — **Змінити режим** (`Коротко` / `Детально` / `Код` — у режимі `Код` робить скріншот екрана для `[Vision]`-моделі)
                - `{hide}` — **Показати / Сховати** суфлер
                - `{click}` — **Click-Through** (кліки проходять крізь вікно)
                - `{reset}` — **Новий чат** (очистити контекст і почати заново)
                """;
    }

    private static string Fallback(string? value, string defaultValue) =>
        string.IsNullOrWhiteSpace(value) ? defaultValue : value.Trim();

    private void RunOnUi(Action action)
    {
        if (_dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            _dispatcher.BeginInvoke(action);
        }
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private static SolidColorBrush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _orchestrator.TranscriptAdded -= OnTranscriptAdded;
        _orchestrator.AnswerUpdated -= OnAnswerUpdated;
        _orchestrator.BridgeStatusChanged -= OnBridgeStatusChanged;
        _orchestrator.AudioStatusChanged -= OnAudioStatusChanged;
        _orchestrator.ErrorOccurred -= OnErrorOccurred;
        _orchestrator.ModeChanged -= OnModeChanged;
        _orchestrator.ProviderChanged -= OnProviderChanged;
    }
}
