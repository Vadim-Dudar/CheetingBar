using System.Windows;
using System.Windows.Controls;
using CheetingBar.App.Services;
using CheetingBar.App.Win32;
using CheetingBar.Core.Bridge;
using CheetingBar.Core.Interfaces;
using CheetingBar.Core.Models;
using Color = System.Windows.Media.Color;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace CheetingBar.App.Views;

public partial class SettingsWindow : Window
{
    private static readonly SolidColorBrush ValidTextBrush = Freeze(Color.FromRgb(0x4A, 0xDE, 0x80));
    private static readonly SolidColorBrush ValidBorderBrush = Freeze(Color.FromArgb(0x88, 0x22, 0xC5, 0x5E));
    private static readonly SolidColorBrush InvalidTextBrush = Freeze(Color.FromRgb(0xFB, 0xBF, 0x24));
    private static readonly SolidColorBrush InvalidBorderBrush = Freeze(Color.FromArgb(0x88, 0xEF, 0x44, 0x44));

    private readonly IAssistantOrchestrator _orchestrator;
    private readonly Action<AppSettings>? _onSettingsSaved;
    private readonly IVoicePrepInterviewService _voicePrepService;
    private readonly bool _ownsVoicePrepService;
    private OpenRouterCatalogSnapshot _catalog = OpenRouterModelCatalogService.CreateFallbackSnapshot();
    private IReadOnlyList<GroqModelInfo> _groqModels = OpenRouterModelCatalogService.CreateFallbackGroqModels();
    private bool _isInitializing = true;
    private bool _isSyncingKeys;
    private bool _isSyncingModelSelection;
    private bool _showOpenRouterKey;
    private bool _showGroqKey;

    public SettingsWindow(
        IAssistantOrchestrator orchestrator,
        Action<AppSettings>? onSettingsSaved = null,
        IVoicePrepInterviewService? voicePrepService = null)
    {
        _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
        _onSettingsSaved = onSettingsSaved;
        if (voicePrepService is not null)
        {
            _voicePrepService = voicePrepService;
            _ownsVoicePrepService = false;
        }
        else
        {
            _voicePrepService = new VoicePrepInterviewService();
            _ownsVoicePrepService = true;
        }

        InitializeComponent();
        LoadValuesFromCurrentSettings();
        _isInitializing = false;

        Loaded += async (_, _) =>
        {
            await Task.WhenAll(
                LoadGroqModelsAsync(forceRefresh: false),
                LoadOpenRouterCatalogAsync(forceRefresh: false));
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        NativeMethods.ApplyCaptureExclusion(this);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_ownsVoicePrepService)
        {
            _voicePrepService.Dispose();
        }

        base.OnClosed(e);
    }

    private void LoadValuesFromCurrentSettings()
    {
        var settings = _orchestrator.Settings.Clone();

        // 1. Unified API Keys
        SetGroqKeyValue(settings.GroqApiKey);
        SetOpenRouterKeyValue(settings.OpenRouterApiKey);

        // 2. LLM Provider & Models
        var providerOptions = new List<ProviderOption>
        {
            new(LlmProvider.Groq, "Groq API ⚡ — найшвидший LPU (~0.2с, 1 ключ із Whisper) (рекомендовано)"),
            new(LlmProvider.OpenRouter, "OpenRouter API — каталог моделей (:free та платні)")
        };
        ProviderCombo.ItemsSource = providerOptions;
        ProviderCombo.SelectedItem = providerOptions.FirstOrDefault(p => p.Provider == settings.Provider)
            ?? providerOptions[0];

        var reasoningOptions = new List<ReasoningOption>
        {
            new(ReasoningEffortLevel.Auto, "Auto — поведінка моделі за замовчуванням"),
            new(ReasoningEffortLevel.None, "None — вимкнути міркування (максимальна швидкість)"),
            new(ReasoningEffortLevel.Low, "Low — швидке легке міркування"),
            new(ReasoningEffortLevel.Medium, "Medium — баланс швидкості та глибини"),
            new(ReasoningEffortLevel.High, "High — глибоке міркування")
        };

        GroqLlmModelIdBox.Text = settings.GroqLlmModel;
        GroqReasoningCombo.ItemsSource = reasoningOptions;
        GroqReasoningCombo.SelectedItem = reasoningOptions.FirstOrDefault(r => r.Level == settings.GroqReasoningEffort)
            ?? reasoningOptions[1];

        OpenRouterLlmModelIdBox.Text = settings.OpenRouterLlmModel;
        OpenRouterReasoningCombo.ItemsSource = reasoningOptions;
        OpenRouterReasoningCombo.SelectedItem = reasoningOptions.FirstOrDefault(r => r.Level == settings.OpenRouterReasoningEffort)
            ?? reasoningOptions[0];

        UpdateLlmProviderPanelsVisibility(settings.Provider);

        // 3. Cloud STT Provider
        var sttOptions = new List<SttProviderOption>
        {
            new(SttProvider.Groq, "Groq Whisper — безкоштовно, найшвидший (~0.3с) (рекомендовано)"),
            new(SttProvider.OpenRouter, "OpenRouter STT / Audio — через ключ OpenRouter")
        };
        SttProviderCombo.ItemsSource = sttOptions;
        SttProviderCombo.SelectedItem = sttOptions.FirstOrDefault(s => s.Provider == settings.SttProvider)
            ?? sttOptions[0];

        var groqSttModels = new List<GroqModelOption>
        {
            new("whisper-large-v3", "whisper-large-v3 — максимальна точність (рекомендовано)"),
            new("whisper-large-v3-turbo", "whisper-large-v3-turbo — максимальна швидкість")
        };
        if (!string.IsNullOrWhiteSpace(settings.GroqSttModel) &&
            !groqSttModels.Any(m => string.Equals(m.ModelId, settings.GroqSttModel, StringComparison.OrdinalIgnoreCase)))
        {
            groqSttModels.Insert(0, new GroqModelOption(settings.GroqSttModel, settings.GroqSttModel));
        }

        GroqSttModelCombo.ItemsSource = groqSttModels;
        GroqSttModelCombo.SelectedItem = groqSttModels.FirstOrDefault(m =>
            string.Equals(m.ModelId, settings.GroqSttModel, StringComparison.OrdinalIgnoreCase))
            ?? groqSttModels[0];

        OpenRouterSttModelIdBox.Text = settings.OpenRouterSttModel;
        OpenRouterSttDedicatedCheckBox.IsChecked = settings.OpenRouterSttUsesTranscriptionEndpoint;

        var languageOptions = new List<LanguageOption>
        {
            new(AppSettings.DefaultSttLanguage, "Українська + English терміни (uk) — рекомендовано"),
            new(AppSettings.EnglishSttLanguage, "English (en) — лише англійська")
        };

        var normalizedLang = AppSettings.NormalizeSttLanguage(settings.SttLanguage);
        SttLanguageCombo.ItemsSource = languageOptions;
        SttLanguageCombo.SelectedItem = languageOptions.FirstOrDefault(l =>
            string.Equals(l.Code, normalizedLang, StringComparison.OrdinalIgnoreCase))
            ?? languageOptions[0];

        SttCustomTermsTextBox.Text = settings.SttCustomTerms ?? string.Empty;

        UpdateSttPanelsVisibility(settings.SttProvider);
        ApplyGroqModelsToCombo();
        ApplyCatalogToModelCombos();

        // 4. Audio (WASAPI)
        var outputOptions = new List<DeviceOption>
        {
            new(null, "За замовчуванням (системний вивід)")
        };

        try
        {
            foreach (var dev in _orchestrator.GetOutputDevices())
            {
                var suffix = dev.IsDefault ? " (за замовч.)" : string.Empty;
                outputOptions.Add(new DeviceOption(dev.Id, dev.Name + suffix));
            }
        }
        catch
        {
            // Keep default option if enumeration fails.
        }

        OutputDeviceCombo.ItemsSource = outputOptions;
        OutputDeviceCombo.SelectedItem = outputOptions.FirstOrDefault(o => o.Id == settings.LoopbackDeviceId)
            ?? outputOptions[0];
        CaptureSystemCheckBox.IsChecked = settings.CaptureSystemAudio;

        var inputOptions = new List<DeviceOption>
        {
            new(null, "За замовчуванням (мікрофон)")
        };

        try
        {
            foreach (var dev in _orchestrator.GetInputDevices())
            {
                var suffix = dev.IsDefault ? " (за замовч.)" : string.Empty;
                inputOptions.Add(new DeviceOption(dev.Id, dev.Name + suffix));
            }
        }
        catch
        {
            // Keep default option if enumeration fails.
        }

        InputDeviceCombo.ItemsSource = inputOptions;
        InputDeviceCombo.SelectedItem = inputOptions.FirstOrDefault(o => o.Id == settings.MicrophoneDeviceId)
            ?? inputOptions[0];
        CaptureMicCheckBox.IsChecked = settings.CaptureMicrophone;
        SuppressMicDuringSystemAudioCheckBox.IsChecked = settings.SuppressMicDuringSystemAudio;

        // 5. Exam Preparation
        SessionContextTextBox.Text = settings.SessionContext ?? string.Empty;
        PrepExpectedQuestionsTextBox.Text = settings.PrepExpectedQuestions ?? string.Empty;
        PrepTeacherPreferencesTextBox.Text = settings.PrepTeacherPreferences ?? string.Empty;

        // 6. Teleprompter Appearance
        OpacitySlider.Value = Math.Clamp(Math.Round(settings.OverlayOpacity * 100.0), 40, 100);
        FontSizeSlider.Value = Math.Clamp(Math.Round(settings.OverlayFontSize), 12, 24);
        WidthPercentSlider.Value = Math.Clamp(Math.Round(settings.OverlayWidthPercent * 100.0), 25, 60);
        StartClickThroughCheckBox.IsChecked = settings.StartClickThrough;
        CaptureScreenInCodeModeCheckBox.IsChecked = settings.CaptureScreenInCodeMode;
        UpdateSliderLabels();

        var modeOptions = new List<ModeOption>
        {
            new(AnswerMode.Short, "Коротко (2 розмовні міні-абзаци для зачитування)"),
            new(AnswerMode.Detailed, "Детально (3–4 живі міні-абзаци з прикладом)"),
            new(AnswerMode.Code, "Код (коротка жива фраза + чистий код)")
        };
        DefaultModeCombo.ItemsSource = modeOptions;
        DefaultModeCombo.SelectedItem = modeOptions.FirstOrDefault(m => m.Mode == settings.DefaultAnswerMode)
            ?? modeOptions[0];

        // 7. Hotkeys
        HotkeyAskBox.Text = settings.Hotkeys.Ask;
        HotkeyVisibilityBox.Text = settings.Hotkeys.ToggleVisibility;
        HotkeyClickThroughBox.Text = settings.Hotkeys.ToggleClickThrough;
        HotkeyCycleModeBox.Text = settings.Hotkeys.CycleMode;
        HotkeyNewChatBox.Text = settings.Hotkeys.NewChat;
        HotkeyPauseBox.Text = settings.Hotkeys.TogglePause;
        HotkeyScrollUpBox.Text = settings.Hotkeys.ScrollUp;
        HotkeyScrollDownBox.Text = settings.Hotkeys.ScrollDown;
    }

    private async Task LoadGroqModelsAsync(bool forceRefresh)
    {
        RefreshGroqModelsButton.IsEnabled = false;
        try
        {
            var key = GetGroqKeyValue();
            _groqModels = await _orchestrator.GetGroqChatModelsAsync(key, forceRefresh);
            ApplyGroqModelsToCombo();
        }
        catch
        {
            // Keep existing list on transient network error.
        }
        finally
        {
            RefreshGroqModelsButton.IsEnabled = true;
        }
    }

    private void ApplyGroqModelsToCombo()
    {
        _isSyncingModelSelection = true;
        try
        {
            GroqLlmModelCombo.ItemsSource = _groqModels;
            var currentId = GroqLlmModelIdBox.Text.Trim();
            GroqLlmModelCombo.SelectedItem = _groqModels.FirstOrDefault(m =>
                string.Equals(m.Id, currentId, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _isSyncingModelSelection = false;
        }
    }

    private async Task LoadOpenRouterCatalogAsync(bool forceRefresh)
    {
        RefreshModelsButton.IsEnabled = false;
        OpenRouterLlmMetaText.Text = "Завантаження актуального каталогу моделей OpenRouter...";

        try
        {
            var key = GetOpenRouterKeyValue();
            _catalog = await _orchestrator.GetOpenRouterCatalogAsync(key, forceRefresh);
            ApplyCatalogToModelCombos();
        }
        catch (Exception ex)
        {
            OpenRouterLlmMetaText.Text = $"Не вдалося оновити каталог ({ex.Message}). Можна ввести ID моделі вручну.";
        }
        finally
        {
            RefreshModelsButton.IsEnabled = true;
        }
    }

    private void ApplyCatalogToModelCombos()
    {
        _isSyncingModelSelection = true;
        try
        {
            var llmModels = _catalog.LlmModels.ToList();

            OpenRouterLlmModelCombo.ItemsSource = llmModels;

            var currentLlmId = OpenRouterLlmModelIdBox.Text.Trim();
            var matchedLlm = llmModels.FirstOrDefault(m =>
                string.Equals(m.Id, currentLlmId, StringComparison.OrdinalIgnoreCase));
            OpenRouterLlmModelCombo.SelectedItem = matchedLlm;

            UpdateLlmMetaText(currentLlmId);

            var sttModels = _catalog.SttModels.ToList();

            OpenRouterSttModelCombo.ItemsSource = sttModels;
            var currentSttId = OpenRouterSttModelIdBox.Text.Trim();
            OpenRouterSttModelCombo.SelectedItem = sttModels.FirstOrDefault(m =>
                string.Equals(m.Id, currentSttId, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _isSyncingModelSelection = false;
        }
    }

    private void UpdateLlmMetaText(string modelId)
    {
        var model = _catalog.LlmModels.FirstOrDefault(m =>
            string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));

        if (model is null)
        {
            var sourceHint = _catalog.IsFromFallback ? "офлайн-список" : $"каталог OpenRouter ({_catalog.LlmModels.Count} моделей)";
            OpenRouterLlmMetaText.Text = $"Власний ID моделі ({sourceHint}).";
            return;
        }

        var parts = new List<string>
        {
            model.IsFree
                ? "✓ Безкоштовна ($0)"
                : $"Платна (~${model.PromptPricePerMillion:0.##} / ${model.CompletionPricePerMillion:0.##} за 1M токенів)"
        };

        parts.Add(model.SupportsReasoning
            ? "🧠 Підтримує Reasoning"
            : "⚡ Без окремого Reasoning (авто-фолбек)");

        if (model.SupportsVision)
        {
            parts.Add("👁 Підтримує Vision");
        }

        if (model.ContextLength > 0)
        {
            parts.Add($"Контекст: {model.ContextLength / 1000}k");
        }

        if (_catalog.IsFromFallback)
        {
            parts.Add("резервний список — натисни ↻ Оновити");
        }

        OpenRouterLlmMetaText.Text = string.Join(" · ", parts);
    }

    private void UpdateLlmProviderPanelsVisibility(LlmProvider provider)
    {
        GroqLlmPanel.Visibility = provider == LlmProvider.Groq ? Visibility.Visible : Visibility.Collapsed;
        OpenRouterLlmPanel.Visibility = provider == LlmProvider.OpenRouter ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateSttPanelsVisibility(SttProvider provider)
    {
        bool isGroq = provider == SttProvider.Groq;
        GroqSttPanel.Visibility = isGroq ? Visibility.Visible : Visibility.Collapsed;
        OpenRouterSttPanel.Visibility = isGroq ? Visibility.Collapsed : Visibility.Visible;
    }

    private string GetOpenRouterKeyValue() =>
        _showOpenRouterKey ? OpenRouterKeyPlainBox.Text.Trim() : OpenRouterKeyPasswordBox.Password.Trim();

    private void SetOpenRouterKeyValue(string? value)
    {
        _isSyncingKeys = true;
        try
        {
            var text = (value ?? string.Empty).Trim();
            OpenRouterKeyPasswordBox.Password = text;
            OpenRouterKeyPlainBox.Text = text;
        }
        finally
        {
            _isSyncingKeys = false;
        }
    }

    private string GetGroqKeyValue() =>
        _showGroqKey ? GroqKeyPlainBox.Text.Trim() : GroqKeyPasswordBox.Password.Trim();

    private void SetGroqKeyValue(string? value)
    {
        _isSyncingKeys = true;
        try
        {
            var text = (value ?? string.Empty).Trim();
            GroqKeyPasswordBox.Password = text;
            GroqKeyPlainBox.Text = text;
        }
        finally
        {
            _isSyncingKeys = false;
        }
    }

    private void OpenRouterKeyPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_isSyncingKeys)
        {
            return;
        }

        _isSyncingKeys = true;
        OpenRouterKeyPlainBox.Text = OpenRouterKeyPasswordBox.Password;
        _isSyncingKeys = false;
    }

    private void OpenRouterKeyPlainBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isSyncingKeys)
        {
            return;
        }

        _isSyncingKeys = true;
        OpenRouterKeyPasswordBox.Password = OpenRouterKeyPlainBox.Text;
        _isSyncingKeys = false;
    }

    private void ToggleOpenRouterKeyVisButton_Click(object sender, RoutedEventArgs e)
    {
        _showOpenRouterKey = !_showOpenRouterKey;
        OpenRouterKeyPlainBox.Visibility = _showOpenRouterKey ? Visibility.Visible : Visibility.Collapsed;
        OpenRouterKeyPasswordBox.Visibility = _showOpenRouterKey ? Visibility.Collapsed : Visibility.Visible;
        ToggleOpenRouterKeyVisButton.Content = _showOpenRouterKey ? "🙈" : "👁";
    }

    private void GroqKeyPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_isSyncingKeys)
        {
            return;
        }

        _isSyncingKeys = true;
        GroqKeyPlainBox.Text = GroqKeyPasswordBox.Password;
        _isSyncingKeys = false;
    }

    private void GroqKeyPlainBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isSyncingKeys)
        {
            return;
        }

        _isSyncingKeys = true;
        GroqKeyPasswordBox.Password = GroqKeyPlainBox.Text;
        _isSyncingKeys = false;
    }

    private void ToggleGroqKeyVisButton_Click(object sender, RoutedEventArgs e)
    {
        _showGroqKey = !_showGroqKey;
        GroqKeyPlainBox.Visibility = _showGroqKey ? Visibility.Visible : Visibility.Collapsed;
        GroqKeyPasswordBox.Visibility = _showGroqKey ? Visibility.Collapsed : Visibility.Visible;
        ToggleGroqKeyVisButton.Content = _showGroqKey ? "🙈" : "👁";
    }

    private async void TestOpenRouterButton_Click(object sender, RoutedEventArgs e)
    {
        TestOpenRouterButton.IsEnabled = false;
        OpenRouterStatusBorder.Visibility = Visibility.Visible;
        OpenRouterStatusSummaryText.Text = "Перевірка ключа OpenRouter...";
        OpenRouterStatusSummaryText.Foreground = InvalidTextBrush;
        OpenRouterStatusDetailsText.Text = string.Empty;

        try
        {
            var key = GetOpenRouterKeyValue();
            var result = await _orchestrator.TestOpenRouterKeyAsync(key);
            OpenRouterStatusSummaryText.Text = result.Summary;
            OpenRouterStatusSummaryText.Foreground = result.IsValid ? ValidTextBrush : InvalidTextBrush;
            OpenRouterStatusBorder.BorderBrush = result.IsValid ? ValidBorderBrush : InvalidBorderBrush;
            OpenRouterStatusDetailsText.Text = result.Details ?? string.Empty;

            if (result.IsValid)
            {
                await LoadOpenRouterCatalogAsync(forceRefresh: true);
            }
        }
        finally
        {
            TestOpenRouterButton.IsEnabled = true;
        }
    }

    private async void TestGroqButton_Click(object sender, RoutedEventArgs e)
    {
        TestGroqButton.IsEnabled = false;
        GroqStatusBorder.Visibility = Visibility.Visible;
        GroqStatusSummaryText.Text = "Перевірка ключа Groq...";
        GroqStatusSummaryText.Foreground = InvalidTextBrush;
        GroqStatusDetailsText.Text = string.Empty;

        try
        {
            var key = GetGroqKeyValue();
            var result = await _orchestrator.TestGroqKeyAsync(key);
            GroqStatusSummaryText.Text = result.Summary;
            GroqStatusSummaryText.Foreground = result.IsValid ? ValidTextBrush : InvalidTextBrush;
            GroqStatusBorder.BorderBrush = result.IsValid ? ValidBorderBrush : InvalidBorderBrush;
            GroqStatusDetailsText.Text = result.Details ?? string.Empty;

            if (result.IsValid)
            {
                await LoadGroqModelsAsync(forceRefresh: true);
            }
        }
        finally
        {
            TestGroqButton.IsEnabled = true;
        }
    }

    private async void RefreshGroqModelsButton_Click(object sender, RoutedEventArgs e)
    {
        await LoadGroqModelsAsync(forceRefresh: true);
    }

    private async void RefreshModelsButton_Click(object sender, RoutedEventArgs e)
    {
        await LoadOpenRouterCatalogAsync(forceRefresh: true);
    }

    private void ProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProviderCombo.SelectedItem is ProviderOption selected)
        {
            UpdateLlmProviderPanelsVisibility(selected.Provider);
        }
    }

    private void GroqLlmModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || _isSyncingModelSelection)
        {
            return;
        }

        if (GroqLlmModelCombo.SelectedItem is GroqModelInfo selected)
        {
            _isSyncingModelSelection = true;
            GroqLlmModelIdBox.Text = selected.Id;
            _isSyncingModelSelection = false;
        }
    }

    private void OpenRouterLlmModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || _isSyncingModelSelection)
        {
            return;
        }

        if (OpenRouterLlmModelCombo.SelectedItem is OpenRouterModelInfo selected)
        {
            _isSyncingModelSelection = true;
            OpenRouterLlmModelIdBox.Text = selected.Id;
            _isSyncingModelSelection = false;
            UpdateLlmMetaText(selected.Id);
        }
    }

    private void OpenRouterLlmModelIdBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isInitializing || _isSyncingModelSelection)
        {
            return;
        }

        var typedId = OpenRouterLlmModelIdBox.Text.Trim();
        var matched = _catalog.LlmModels.FirstOrDefault(m =>
            string.Equals(m.Id, typedId, StringComparison.OrdinalIgnoreCase));

        _isSyncingModelSelection = true;
        OpenRouterLlmModelCombo.SelectedItem = matched;
        _isSyncingModelSelection = false;

        UpdateLlmMetaText(typedId);
    }

    private void SttProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SttProviderCombo.SelectedItem is SttProviderOption selected)
        {
            UpdateSttPanelsVisibility(selected.Provider);
        }
    }

    private void OpenRouterSttModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || _isSyncingModelSelection)
        {
            return;
        }

        if (OpenRouterSttModelCombo.SelectedItem is OpenRouterModelInfo selected)
        {
            _isSyncingModelSelection = true;
            OpenRouterSttModelIdBox.Text = selected.Id;
            OpenRouterSttDedicatedCheckBox.IsChecked = selected.IsTranscriptionEndpoint;
            _isSyncingModelSelection = false;
        }
    }

    private void UpdateSliderLabels()
    {
        if (OpacityValueText is not null)
        {
            OpacityValueText.Text = $"{(int)Math.Round(OpacitySlider.Value)}%";
        }

        if (FontSizeValueText is not null)
        {
            FontSizeValueText.Text = $"{(int)Math.Round(FontSizeSlider.Value)} pt";
        }

        if (WidthPercentValueText is not null)
        {
            WidthPercentValueText.Text = $"{(int)Math.Round(WidthPercentSlider.Value)}%";
        }
    }

    private void AppearanceSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing)
        {
            return;
        }

        UpdateSliderLabels();
    }

    private void ApplyNumpadPresetButton_Click(object sender, RoutedEventArgs e)
    {
        var preset = HotkeySettings.CreateNumpadPreset();
        HotkeyAskBox.Text = preset.Ask;
        HotkeyVisibilityBox.Text = preset.ToggleVisibility;
        HotkeyClickThroughBox.Text = preset.ToggleClickThrough;
        HotkeyCycleModeBox.Text = preset.CycleMode;
        HotkeyNewChatBox.Text = preset.NewChat;
        HotkeyPauseBox.Text = preset.TogglePause;
        HotkeyScrollUpBox.Text = preset.ScrollUp;
        HotkeyScrollDownBox.Text = preset.ScrollDown;
        ValidationErrorText.Text = string.Empty;
    }

    private AppSettings BuildCandidateSettings(out string? validationError)
    {
        validationError = null;
        var updated = _orchestrator.Settings.Clone();

        updated.GroqApiKey = GetGroqKeyValue();
        updated.OpenRouterApiKey = GetOpenRouterKeyValue();

        if (ProviderCombo.SelectedItem is ProviderOption selectedProvider)
        {
            updated.Provider = selectedProvider.Provider;
        }

        updated.GroqLlmModel = string.IsNullOrWhiteSpace(GroqLlmModelIdBox.Text)
            ? AppSettings.DefaultGroqLlmModel
            : GroqLlmModelIdBox.Text.Trim();

        if (GroqReasoningCombo.SelectedItem is ReasoningOption selectedGroqReasoning)
        {
            updated.GroqReasoningEffort = selectedGroqReasoning.Level;
        }

        updated.OpenRouterLlmModel = string.IsNullOrWhiteSpace(OpenRouterLlmModelIdBox.Text)
            ? AppSettings.DefaultOpenRouterLlmModel
            : OpenRouterLlmModelIdBox.Text.Trim();

        if (OpenRouterReasoningCombo.SelectedItem is ReasoningOption selectedReasoning)
        {
            updated.OpenRouterReasoningEffort = selectedReasoning.Level;
        }

        if (SttProviderCombo.SelectedItem is SttProviderOption selectedStt)
        {
            updated.SttProvider = selectedStt.Provider;
        }

        if (GroqSttModelCombo.SelectedItem is GroqModelOption selectedGroqModel)
        {
            updated.GroqSttModel = selectedGroqModel.ModelId;
        }

        updated.OpenRouterSttModel = string.IsNullOrWhiteSpace(OpenRouterSttModelIdBox.Text)
            ? AppSettings.DefaultOpenRouterSttModel
            : OpenRouterSttModelIdBox.Text.Trim();
        updated.OpenRouterSttUsesTranscriptionEndpoint = OpenRouterSttDedicatedCheckBox.IsChecked == true;

        if (SttLanguageCombo.SelectedItem is LanguageOption selectedLang)
        {
            updated.SttLanguage = selectedLang.Code;
        }

        updated.SttCustomTerms = SttCustomTermsTextBox.Text?.Trim() ?? string.Empty;

        updated.CaptureSystemAudio = CaptureSystemCheckBox.IsChecked == true;
        updated.LoopbackDeviceId = (OutputDeviceCombo.SelectedItem as DeviceOption)?.Id;

        updated.CaptureMicrophone = CaptureMicCheckBox.IsChecked == true;
        updated.MicrophoneDeviceId = (InputDeviceCombo.SelectedItem as DeviceOption)?.Id;
        updated.SuppressMicDuringSystemAudio = SuppressMicDuringSystemAudioCheckBox.IsChecked == true;

        updated.SessionContext = SessionContextTextBox.Text?.Trim() ?? string.Empty;
        updated.PrepExpectedQuestions = PrepExpectedQuestionsTextBox.Text?.Trim() ?? string.Empty;
        updated.PrepTeacherPreferences = PrepTeacherPreferencesTextBox.Text?.Trim() ?? string.Empty;

        updated.OverlayOpacity = Math.Clamp(OpacitySlider.Value / 100.0, 0.40, 1.0);
        updated.OverlayFontSize = Math.Clamp(FontSizeSlider.Value, 12.0, 24.0);
        updated.OverlayWidthPercent = Math.Clamp(WidthPercentSlider.Value / 100.0, 0.25, 0.60);
        updated.StartClickThrough = StartClickThroughCheckBox.IsChecked == true;
        updated.CaptureScreenInCodeMode = CaptureScreenInCodeModeCheckBox.IsChecked == true;

        if (DefaultModeCombo.SelectedItem is ModeOption selectedMode)
        {
            updated.DefaultAnswerMode = selectedMode.Mode;
        }

        updated.Hotkeys = new HotkeySettings
        {
            Ask = HotkeyAskBox.Text.Trim(),
            ToggleVisibility = HotkeyVisibilityBox.Text.Trim(),
            ToggleClickThrough = HotkeyClickThroughBox.Text.Trim(),
            CycleMode = HotkeyCycleModeBox.Text.Trim(),
            NewChat = HotkeyNewChatBox.Text.Trim(),
            TogglePause = HotkeyPauseBox.Text.Trim(),
            ScrollUp = HotkeyScrollUpBox.Text.Trim(),
            ScrollDown = HotkeyScrollDownBox.Text.Trim()
        };

        var hotkeysToValidate = new (string Name, string Value)[]
        {
            ("Відповісти", updated.Hotkeys.Ask),
            ("Показати/Сховати", updated.Hotkeys.ToggleVisibility),
            ("Click-Through", updated.Hotkeys.ToggleClickThrough),
            ("Змінити режим", updated.Hotkeys.CycleMode),
            ("Новий чат", updated.Hotkeys.NewChat),
            ("Пауза", updated.Hotkeys.TogglePause),
            ("Прокрутка вгору", updated.Hotkeys.ScrollUp),
            ("Прокрутка вниз", updated.Hotkeys.ScrollDown)
        };

        foreach (var (name, value) in hotkeysToValidate)
        {
            if (!string.IsNullOrWhiteSpace(value) && !GlobalHotkeyManager.TryParseHotkey(value, out _, out _))
            {
                validationError = $"Невірний формат гарячої клавіші «{name}»: {value}";
                return updated;
            }
        }

        return updated;
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        ValidationErrorText.Text = string.Empty;

        var updated = BuildCandidateSettings(out var validationError);
        if (validationError is not null)
        {
            ValidationErrorText.Text = validationError;
            return;
        }

        SaveButton.IsEnabled = false;
        try
        {
            await _orchestrator.UpdateSettingsAsync(updated);
            _onSettingsSaved?.Invoke(updated);
            Close();
        }
        catch (Exception ex)
        {
            ValidationErrorText.Text = $"Помилка збереження: {ex.Message}";
            SaveButton.IsEnabled = true;
        }
    }

    private void VoicePrepInterviewButton_Click(object sender, RoutedEventArgs e)
    {
        var candidateSettings = BuildCandidateSettings(out _);
        var dialog = new VoicePrepWindow(_orchestrator, _voicePrepService, candidateSettings)
        {
            Owner = this
        };

        if (dialog.ShowDialog() == true && dialog.ResultSynthesis is { } synthesis)
        {
            SessionContextTextBox.Text = synthesis.SessionContext;
            PrepExpectedQuestionsTextBox.Text = synthesis.PrepExpectedQuestions;
            PrepTeacherPreferencesTextBox.Text = synthesis.PrepTeacherPreferences;
            SttCustomTermsTextBox.Text = synthesis.SttCustomTerms;
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OpenAuthorGitHubButton_Click(object sender, RoutedEventArgs e)
    {
        AppLinks.OpenUrl(AppLinks.AuthorGitHubUrl);
    }

    private void OpenRepositoryButton_Click(object sender, RoutedEventArgs e)
    {
        AppLinks.OpenUrl(AppLinks.RepositoryUrl);
    }

    private static SolidColorBrush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private sealed record DeviceOption(string? Id, string DisplayName);

    private sealed record ModeOption(AnswerMode Mode, string Label);

    private sealed record ProviderOption(LlmProvider Provider, string Label);

    private sealed record SttProviderOption(SttProvider Provider, string Label);

    private sealed record GroqModelOption(string ModelId, string Label);

    private sealed record ReasoningOption(ReasoningEffortLevel Level, string Label);

    private sealed record LanguageOption(string Code, string Label);
}
