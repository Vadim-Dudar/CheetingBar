using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CheetingBar.App.Services;
using CheetingBar.App.Win32;
using CheetingBar.Core.Interfaces;
using CheetingBar.Core.Models;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace CheetingBar.App.Views;

public partial class VoicePrepWindow : Window
{
    private const double AudioBarMaxWidth = 258.0;

    private static readonly SolidColorBrush MicIdleBg = Freeze(Color.FromRgb(0x02, 0x84, 0xC7));
    private static readonly SolidColorBrush MicIdleBorder = Freeze(Color.FromRgb(0x38, 0xBD, 0xF8));
    private static readonly SolidColorBrush MicRecordingBg = Freeze(Color.FromRgb(0xDC, 0x26, 0x26));
    private static readonly SolidColorBrush MicRecordingBorder = Freeze(Color.FromRgb(0xF8, 0x71, 0x71));
    private static readonly SolidColorBrush MicBusyBg = Freeze(Color.FromRgb(0x47, 0x55, 0x69));
    private static readonly SolidColorBrush MicBusyBorder = Freeze(Color.FromRgb(0x94, 0xA3, 0xB8));

    private static readonly SolidColorBrush AssistantBubbleBg = Freeze(Color.FromArgb(0x30, 0x38, 0xBD, 0xF8));
    private static readonly SolidColorBrush AssistantBubbleBorder = Freeze(Color.FromArgb(0x66, 0x38, 0xBD, 0xF8));
    private static readonly SolidColorBrush UserBubbleBg = Freeze(Color.FromArgb(0x2C, 0x10, 0xB9, 0x81));
    private static readonly SolidColorBrush UserBubbleBorder = Freeze(Color.FromArgb(0x66, 0x34, 0xD3, 0x99));
    private static readonly SolidColorBrush RoleLabelAssistantBrush = Freeze(Color.FromRgb(0x7D, 0xD3, 0xFC));
    private static readonly SolidColorBrush RoleLabelUserBrush = Freeze(Color.FromRgb(0x6E, 0xE7, 0xB7));
    private static readonly SolidColorBrush BubbleTextBrush = Freeze(Color.FromRgb(0xF1, 0xF5, 0xF9));

    private readonly IAssistantOrchestrator _orchestrator;
    private readonly IVoicePrepInterviewService _interviewService;
    private readonly AppSettings _effectiveSettings;
    private readonly VoicePrepRecorder _recorder = new();
    private readonly List<VoicePrepTurn> _history = new();
    private readonly DispatcherTimer _recordingTimer;

    private CancellationTokenSource? _activeCts;
    private Storyboard? _pulseStoryboard;
    private DateTimeOffset _recordingStartedUtc;
    private bool _isBusy;
    private bool _pausedOrchestratorOnOpen;
    private bool _isClosed;

    public VoicePrepWindow(
        IAssistantOrchestrator orchestrator,
        IVoicePrepInterviewService interviewService,
        AppSettings? settingsOverride = null)
    {
        _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
        _interviewService = interviewService ?? throw new ArgumentNullException(nameof(interviewService));
        _effectiveSettings = (settingsOverride ?? _orchestrator.Settings).Clone();

        InitializeComponent();

        _pulseStoryboard = TryFindResource("MicPulseStoryboard") as Storyboard;

        _recordingTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _recordingTimer.Tick += RecordingTimer_Tick;

        _recorder.AudioLevelChanged += OnRecorderAudioLevelChanged;

        // Pause live orchestrator listening while user dictates prep details so
        // exam prep speech does not pollute the live interview transcript buffer.
        if (!_orchestrator.IsPaused)
        {
            _orchestrator.TogglePause();
            _pausedOrchestratorOnOpen = true;
        }

        AddInitialGreeting();
    }

    public VoicePrepSynthesis? ResultSynthesis { get; private set; }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        NativeMethods.ApplyCaptureExclusion(this);
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;

        _recordingTimer.Stop();
        _recordingTimer.Tick -= RecordingTimer_Tick;

        try
        {
            _activeCts?.Cancel();
            _activeCts?.Dispose();
            _activeCts = null;
        }
        catch
        {
            // Ignore cancellation errors on close.
        }

        _recorder.AudioLevelChanged -= OnRecorderAudioLevelChanged;
        _recorder.Dispose();

        // Purge all in-memory interview history and UI buffers on close.
        _history.Clear();
        ChatMessagesPanel.Children.Clear();
        ManualAnswerBox.Text = string.Empty;
        PreviewSessionContextBox.Text = string.Empty;
        PreviewExpectedQuestionsBox.Text = string.Empty;
        PreviewTeacherPreferencesBox.Text = string.Empty;
        PreviewSttCustomTermsBox.Text = string.Empty;

        if (_pausedOrchestratorOnOpen && _orchestrator.IsPaused)
        {
            _orchestrator.TogglePause();
            _pausedOrchestratorOnOpen = false;
        }

        base.OnClosed(e);
    }

    private void AddInitialGreeting()
    {
        bool isEnglish = string.Equals(
            AppSettings.NormalizeSttLanguage(_effectiveSettings.SttLanguage),
            AppSettings.EnglishSttLanguage,
            StringComparison.OrdinalIgnoreCase);

        string greeting = isEnglish
            ? "Hi! Press the microphone and tell me briefly about your upcoming exam, lab, or defense: the subject, key topics, and what you're presenting."
            : "Привіт! Натисни мікрофон і розкажи коротко: який це предмет, лаба чи іспит, що саме ти здаєш та які головні теми?";

        AppendChatBubble("assistant", greeting);
        StepBadgeText.Text = "Крок 1 · Опис";
    }

    private async void MicToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        HideError();

        if (!_recorder.IsRecording)
        {
            StartVoiceRecording();
        }
        else
        {
            await StopRecordingAndProcessAsync();
        }
    }

    private void StartVoiceRecording()
    {
        try
        {
            string? preferredMicName = ResolvePreferredMicrophoneName();
            _recorder.StartRecording(preferredMicName);

            _recordingStartedUtc = DateTimeOffset.UtcNow;
            RecordingTimerText.Text = "00:00";
            RecordingTimerText.Visibility = Visibility.Visible;
            _recordingTimer.Start();

            MicToggleButton.Content = "⏹";
            MicToggleButton.Background = MicRecordingBg;
            MicToggleButton.BorderBrush = MicRecordingBorder;
            MicStatusText.Text = "Слухаю... Натисни ще раз, щоб зупинити та надіслати";

            AudioLevelRing.Opacity = 0.55;
            _pulseStoryboard?.Begin(this, true);

            SendManualButton.IsEnabled = false;
            ForceSynthesizeButton.IsEnabled = false;
        }
        catch (Exception ex)
        {
            StopRecordingVisuals();
            ShowError($"Не вдалося увімкнути мікрофон: {ex.Message}");
        }
    }

    private async Task StopRecordingAndProcessAsync()
    {
        byte[] wavBytes = _recorder.StopRecordingAndEncodeWav();
        StopRecordingVisuals();

        if (wavBytes.Length <= 44)
        {
            ShowError("Запис порожній — спробуй сказати трохи довше.");
            UpdateActionButtonsState();
            return;
        }

        SetBusy(true, "Розпізнаю голос через STT...");

        using var cts = ReplaceActiveCts();
        string transcript;
        try
        {
            transcript = await _interviewService.TranscribeVoiceAsync(wavBytes, _effectiveSettings, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                ShowError($"Помилка розпізнавання мовлення: {ex.Message}");
                SetBusy(false, "Натисни мікрофон, щоб спробувати ще раз");
            }
            return;
        }
        finally
        {
            Array.Clear(wavBytes, 0, wavBytes.Length);
        }

        if (_isClosed)
        {
            return;
        }

        transcript = (transcript ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(transcript))
        {
            ShowError("Не вдалося розпізнати мовлення. Спробуй говорити чіткіше або допиши текстом нижче.");
            SetBusy(false, "Натисни мікрофон, щоб повторити");
            return;
        }

        await SubmitUserAnswerAsync(transcript, cts.Token);
    }

    private async void SendManualButton_Click(object sender, RoutedEventArgs e)
    {
        await SubmitManualTextAsync();
    }

    private async void ManualAnswerBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            await SubmitManualTextAsync();
        }
    }

    private async Task SubmitManualTextAsync()
    {
        if (_isBusy || _recorder.IsRecording)
        {
            return;
        }

        string text = ManualAnswerBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        HideError();
        ManualAnswerBox.Text = string.Empty;

        using var cts = ReplaceActiveCts();
        await SubmitUserAnswerAsync(text, cts.Token);
    }

    private async Task SubmitUserAnswerAsync(string userText, CancellationToken ct)
    {
        _history.Add(new VoicePrepTurn("user", userText));
        AppendChatBubble("user", userText);

        SetBusy(true, "AI аналізує відповідь...");

        try
        {
            var step = await _interviewService.AdvanceInterviewAsync(_history, _effectiveSettings, ct);
            if (_isClosed)
            {
                return;
            }

            if (step.IsComplete && step.Synthesis is not null)
            {
                EnterReviewPhase(step.Synthesis);
            }
            else if (!string.IsNullOrWhiteSpace(step.NextQuestion))
            {
                _history.Add(new VoicePrepTurn("assistant", step.NextQuestion));
                AppendChatBubble("assistant", step.NextQuestion);
                StepBadgeText.Text = $"Питання {Math.Max(1, step.QuestionNumber)}/{Math.Max(1, step.MaxQuestions)}";
                SetBusy(false, "Натисни мікрофон, щоб відповісти на уточнення");
            }
            else if (step.Synthesis is not null)
            {
                EnterReviewPhase(step.Synthesis);
            }
            else
            {
                ShowError("AI повернув порожню відповідь. Спробуй натиснути «Згенерувати зараз».");
                SetBusy(false, "Натисни мікрофон або «Згенерувати зараз»");
            }
        }
        catch (OperationCanceledException)
        {
            // Window closed or cancelled.
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                ShowError($"Помилка AI-інтерв'ю: {ex.Message}");
                SetBusy(false, "Натисни мікрофон або «Згенерувати зараз»");
            }
        }
    }

    private async void ForceSynthesizeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _recorder.IsRecording || !HasUserTurn())
        {
            return;
        }

        HideError();
        SetBusy(true, "Формую структуровану підготовку та терміни...");

        using var cts = ReplaceActiveCts();
        try
        {
            var synthesis = await _interviewService.ForceSynthesizeAsync(_history, _effectiveSettings, cts.Token);
            if (!_isClosed)
            {
                EnterReviewPhase(synthesis);
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore cancel.
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                ShowError($"Не вдалося згенерувати підсумок: {ex.Message}");
                SetBusy(false, "Натисни мікрофон або спробуй ще раз");
            }
        }
    }

    private void EnterReviewPhase(VoicePrepSynthesis synthesis)
    {
        SetBusy(false, "Готово!");

        PreviewSessionContextBox.Text = synthesis.SessionContext ?? string.Empty;
        PreviewExpectedQuestionsBox.Text = synthesis.PrepExpectedQuestions ?? string.Empty;
        PreviewTeacherPreferencesBox.Text = synthesis.PrepTeacherPreferences ?? string.Empty;
        PreviewSttCustomTermsBox.Text = synthesis.SttCustomTerms ?? string.Empty;

        InterviewPhaseGrid.Visibility = Visibility.Collapsed;
        ReviewPhaseScroll.Visibility = Visibility.Visible;

        ForceSynthesizeButton.Visibility = Visibility.Collapsed;
        BackToInterviewButton.Visibility = Visibility.Visible;
        ApplyButton.Visibility = Visibility.Visible;

        StepBadgeText.Text = "✓ Готово";
    }

    private void BackToInterviewButton_Click(object sender, RoutedEventArgs e)
    {
        ReviewPhaseScroll.Visibility = Visibility.Collapsed;
        InterviewPhaseGrid.Visibility = Visibility.Visible;

        BackToInterviewButton.Visibility = Visibility.Collapsed;
        ApplyButton.Visibility = Visibility.Collapsed;
        ForceSynthesizeButton.Visibility = Visibility.Visible;

        UpdateActionButtonsState();
        MicStatusText.Text = "Можеш додати ще деталі голосом або натиснути «Згенерувати зараз»";
    }

    private void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        ResultSynthesis = new VoicePrepSynthesis(
            PreviewSessionContextBox.Text?.Trim() ?? string.Empty,
            PreviewExpectedQuestionsBox.Text?.Trim() ?? string.Empty,
            PreviewTeacherPreferencesBox.Text?.Trim() ?? string.Empty,
            PreviewSttCustomTermsBox.Text?.Trim() ?? string.Empty);

        DialogResult = true;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void DismissErrorButton_Click(object sender, RoutedEventArgs e)
    {
        HideError();
    }

    private void RecordingTimer_Tick(object? sender, EventArgs e)
    {
        var elapsed = DateTimeOffset.UtcNow - _recordingStartedUtc;
        RecordingTimerText.Text = elapsed.ToString(@"mm\:ss");
    }

    private void OnRecorderAudioLevelChanged(double level)
    {
        if (_isClosed)
        {
            return;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            if (_isClosed)
            {
                return;
            }

            double clamped = Math.Clamp(level, 0.0, 1.0);
            AudioLevelBarFill.Width = clamped * AudioBarMaxWidth;

            if (_recorder.IsRecording)
            {
                double scale = 1.0 + clamped * 0.44;
                AudioLevelRingScale.ScaleX = scale;
                AudioLevelRingScale.ScaleY = scale;
                AudioLevelRing.Opacity = 0.25 + clamped * 0.65;
            }
            else
            {
                AudioLevelRingScale.ScaleX = 1.0;
                AudioLevelRingScale.ScaleY = 1.0;
                AudioLevelRing.Opacity = 0.0;
            }
        });
    }

    private void StopRecordingVisuals()
    {
        _recordingTimer.Stop();
        RecordingTimerText.Visibility = Visibility.Collapsed;
        _pulseStoryboard?.Stop(this);
        PulseRingOuter.Opacity = 0.0;
        AudioLevelRing.Opacity = 0.0;
        AudioLevelRingScale.ScaleX = 1.0;
        AudioLevelRingScale.ScaleY = 1.0;
        AudioLevelBarFill.Width = 0;

        MicToggleButton.Content = "🎙";
        MicToggleButton.Background = MicIdleBg;
        MicToggleButton.BorderBrush = MicIdleBorder;
    }

    private void SetBusy(bool busy, string statusText)
    {
        _isBusy = busy;
        MicStatusText.Text = statusText;
        MicToggleButton.IsEnabled = !busy;
        ManualAnswerBox.IsEnabled = !busy;
        SendManualButton.IsEnabled = !busy;

        if (busy)
        {
            MicToggleButton.Content = "⏳";
            MicToggleButton.Background = MicBusyBg;
            MicToggleButton.BorderBrush = MicBusyBorder;
            ForceSynthesizeButton.IsEnabled = false;
        }
        else
        {
            MicToggleButton.Content = "🎙";
            MicToggleButton.Background = MicIdleBg;
            MicToggleButton.BorderBrush = MicIdleBorder;
            UpdateActionButtonsState();
        }
    }

    private void UpdateActionButtonsState()
    {
        bool canInteract = !_isBusy && !_recorder.IsRecording;
        SendManualButton.IsEnabled = canInteract;
        ForceSynthesizeButton.IsEnabled = canInteract && HasUserTurn();
    }

    private bool HasUserTurn() =>
        _history.Any(t => string.Equals(t.Role, "user", StringComparison.OrdinalIgnoreCase));

    private CancellationTokenSource ReplaceActiveCts()
    {
        try
        {
            _activeCts?.Cancel();
            _activeCts?.Dispose();
        }
        catch
        {
            // Ignore previous CTS dispose errors.
        }

        var next = new CancellationTokenSource();
        _activeCts = next;
        return next;
    }

    private string? ResolvePreferredMicrophoneName()
    {
        if (string.IsNullOrWhiteSpace(_effectiveSettings.MicrophoneDeviceId))
        {
            return null;
        }

        try
        {
            var match = _orchestrator.GetInputDevices()
                .FirstOrDefault(d => string.Equals(d.Id, _effectiveSettings.MicrophoneDeviceId, StringComparison.OrdinalIgnoreCase));
            return match?.Name;
        }
        catch
        {
            return null;
        }
    }

    private void AppendChatBubble(string role, string text)
    {
        bool isUser = string.Equals(role, "user", StringComparison.OrdinalIgnoreCase);

        var roleText = new TextBlock
        {
            Text = isUser ? "Ти (голос)" : "AI-інтерв'юер",
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = isUser ? RoleLabelUserBrush : RoleLabelAssistantBrush,
            Margin = new Thickness(0, 0, 0, 3)
        };

        var bodyText = new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            Foreground = BubbleTextBrush,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18
        };

        var stack = new StackPanel();
        stack.Children.Add(roleText);
        stack.Children.Add(bodyText);

        var bubble = new Border
        {
            Background = isUser ? UserBubbleBg : AssistantBubbleBg,
            BorderBrush = isUser ? UserBubbleBorder : AssistantBubbleBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(11, 8, 11, 8),
            Margin = isUser ? new Thickness(48, 0, 0, 8) : new Thickness(0, 0, 48, 8),
            HorizontalAlignment = isUser ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Child = stack
        };

        ChatMessagesPanel.Children.Add(bubble);
        ChatScrollViewer.ScrollToEnd();
    }

    private void ShowError(string message)
    {
        ErrorBannerText.Text = message;
        ErrorBanner.Visibility = Visibility.Visible;
    }

    private void HideError()
    {
        ErrorBannerText.Text = string.Empty;
        ErrorBanner.Visibility = Visibility.Collapsed;
    }

    private static SolidColorBrush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
