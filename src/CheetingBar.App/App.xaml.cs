using System.Windows;
using System.Windows.Threading;
using CheetingBar.App.Services;
using CheetingBar.App.ViewModels;
using CheetingBar.App.Views;
using CheetingBar.App.Win32;
using CheetingBar.Core.Audio;
using CheetingBar.Core.Bridge;
using CheetingBar.Core.Config;
using CheetingBar.Core.Interfaces;
using CheetingBar.Core.Models;
using CheetingBar.Core.Orchestration;
using Application = System.Windows.Application;

namespace CheetingBar.App;

public partial class App : Application
{
    private const double HotkeyScrollDeltaPx = 110.0;

    private IAssistantOrchestrator? _orchestrator;
    private IVoicePrepInterviewService? _voicePrepService;
    private MainViewModel? _viewModel;
    private OverlayWindow? _overlayWindow;
    private SettingsWindow? _settingsWindow;
    private VoicePrepWindow? _voicePrepWindow;
    private GlobalHotkeyManager? _hotkeyManager;
    private TrayIconService? _trayIconService;
    private CaptureExclusionGuard? _captureExclusionGuard;
    private bool _isShuttingDown;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // Protect all process-owned top-level popups/menus from screen capture before any UI is created.
        _captureExclusionGuard = new CaptureExclusionGuard();

        // Wire concrete Core services (Pure Cloud API Edition)
        ISettingsStore settingsStore = new SettingsStore();
        ISpeechTranscriptionPipeline audioPipeline = new DualAudioCaptureService();
        IGroqLlmBridge groqBridge = new GroqLlmBridge();
        IOpenRouterBridge openRouterBridge = new OpenRouterLlmBridge();
        IOpenRouterModelCatalogService modelCatalog = new OpenRouterModelCatalogService();
        IScreenCaptureService screenCaptureService = new ScreenCaptureService();
        _voicePrepService = new VoicePrepInterviewService();
        _orchestrator = new AssistantOrchestrator(
            audioPipeline,
            groqBridge,
            openRouterBridge,
            settingsStore,
            modelCatalog,
            screenCaptureService);

        _viewModel = new MainViewModel(_orchestrator, Dispatcher);
        _overlayWindow = new OverlayWindow(_viewModel);
        _hotkeyManager = new GlobalHotkeyManager();
        _trayIconService = new TrayIconService();

        MainWindow = _overlayWindow;

        WireEvents();

        _overlayWindow.ApplyLayoutFromSettings(_orchestrator.Settings, resetPosition: true);
        _trayIconService.UpdateState(_viewModel.IsClickThrough, _viewModel.IsPaused, _viewModel.CurrentProvider);
        _overlayWindow.Show();

        _ = StartOrchestratorAsync();
    }

    private void WireEvents()
    {
        if (_overlayWindow is null || _viewModel is null || _hotkeyManager is null || _trayIconService is null || _orchestrator is null)
        {
            return;
        }

        _overlayWindow.SourceReady += window =>
        {
            _hotkeyManager.Attach(window);
            RegisterHotkeysAndReportConflicts(_orchestrator.Settings.Hotkeys);
        };

        _hotkeyManager.HotkeyPressed += OnGlobalHotkeyPressed;

        _viewModel.OpenSettingsRequested += ShowSettingsWindow;
        _viewModel.OpenVoicePrepRequested += ShowVoicePrepWindow;
        _viewModel.HideOverlayRequested += () => _overlayWindow.Hide();
        _viewModel.ClickThroughChanged += isClickThrough =>
            _trayIconService.UpdateState(isClickThrough, _viewModel.IsPaused, _viewModel.CurrentProvider);
        _viewModel.PauseStateChanged += isPaused =>
            _trayIconService.UpdateState(_viewModel.IsClickThrough, isPaused, _viewModel.CurrentProvider);
        _viewModel.ProviderChanged += provider =>
            _trayIconService.UpdateState(_viewModel.IsClickThrough, _viewModel.IsPaused, provider);

        _trayIconService.ToggleVisibilityRequested += () => Dispatcher.BeginInvoke(() => _overlayWindow.ToggleVisibility());
        _trayIconService.AskNowRequested += () => Dispatcher.BeginInvoke(() => _viewModel.AskNowCommand.Execute(null));
        _trayIconService.OpenPrepRequested += () => Dispatcher.BeginInvoke(() => _viewModel.OpenPrepPanel());
        _trayIconService.ToggleProviderRequested += () => Dispatcher.BeginInvoke(() => _viewModel.ToggleProviderCommand.Execute(null));
        _trayIconService.ToggleClickThroughRequested += () => Dispatcher.BeginInvoke(() => _viewModel.ToggleClickThrough());
        _trayIconService.TogglePauseRequested += () => Dispatcher.BeginInvoke(() => _viewModel.TogglePauseCommand.Execute(null));
        _trayIconService.NewChatRequested += () => Dispatcher.BeginInvoke(() => _viewModel.NewChatCommand.Execute(null));
        _trayIconService.OpenSettingsRequested += () => Dispatcher.BeginInvoke(ShowSettingsWindow);
        _trayIconService.OpenAuthorGitHubRequested += () => AppLinks.OpenUrl(AppLinks.AuthorGitHubUrl);
        _trayIconService.ExitRequested += () => Dispatcher.BeginInvoke(Shutdown);
    }

    private async Task StartOrchestratorAsync()
    {
        if (_orchestrator is null || _viewModel is null)
        {
            return;
        }

        try
        {
            await _orchestrator.StartAsync();
        }
        catch (Exception ex)
        {
            _viewModel.ShowError($"Помилка запуску CheetingBar: {ex.Message}");
        }
    }

    private void OnGlobalHotkeyPressed(HotkeyAction action)
    {
        if (_viewModel is null || _overlayWindow is null)
        {
            return;
        }

        switch (action)
        {
            case HotkeyAction.Ask:
                if (!_overlayWindow.IsVisible)
                {
                    _overlayWindow.ToggleVisibility();
                }

                _viewModel.AskNowCommand.Execute(null);
                break;

            case HotkeyAction.ToggleVisibility:
                _overlayWindow.ToggleVisibility();
                break;

            case HotkeyAction.ToggleClickThrough:
                _viewModel.ToggleClickThrough();
                break;

            case HotkeyAction.CycleMode:
                _viewModel.CycleMode();
                break;

            case HotkeyAction.NewChat:
                _viewModel.NewChatCommand.Execute(null);
                break;

            case HotkeyAction.TogglePause:
                _viewModel.TogglePauseCommand.Execute(null);
                break;

            case HotkeyAction.ScrollUp:
                _overlayWindow.ScrollBy(-HotkeyScrollDeltaPx);
                break;

            case HotkeyAction.ScrollDown:
                _overlayWindow.ScrollBy(HotkeyScrollDeltaPx);
                break;
        }
    }

    private void ShowSettingsWindow()
    {
        if (_orchestrator is null)
        {
            return;
        }

        if (_settingsWindow is not null)
        {
            if (_settingsWindow.WindowState == WindowState.Minimized)
            {
                _settingsWindow.WindowState = WindowState.Normal;
            }

            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_orchestrator, OnSettingsSaved, _voicePrepService);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private void ShowVoicePrepWindow()
    {
        if (_orchestrator is null || _viewModel is null || _voicePrepService is null)
        {
            return;
        }

        if (_voicePrepWindow is not null)
        {
            if (_voicePrepWindow.WindowState == WindowState.Minimized)
            {
                _voicePrepWindow.WindowState = WindowState.Normal;
            }

            _voicePrepWindow.Activate();
            return;
        }

        var dialog = new VoicePrepWindow(_orchestrator, _voicePrepService);
        _voicePrepWindow = dialog;
        if (_overlayWindow is not null && _overlayWindow.IsVisible)
        {
            dialog.Owner = _overlayWindow;
        }

        dialog.Closed += (_, _) =>
        {
            if (ReferenceEquals(_voicePrepWindow, dialog))
            {
                _voicePrepWindow = null;
            }
        };

        if (dialog.ShowDialog() == true && dialog.ResultSynthesis is { } synthesis)
        {
            _viewModel.ApplyVoicePrepSynthesis(synthesis);
        }
    }

    private void OnSettingsSaved(AppSettings updated)
    {
        if (_viewModel is null || _overlayWindow is null)
        {
            return;
        }

        var oldWidth = _overlayWindow.Width;
        _viewModel.ApplySettingsToUi(updated, includeInitialClickThrough: false);
        _overlayWindow.ApplyLayoutFromSettings(updated, resetPosition: false);

        // Keep overlay horizontally centered around its previous midpoint after width changes
        if (Math.Abs(_overlayWindow.Width - oldWidth) > 1.0)
        {
            var workArea = SystemParameters.WorkArea;
            var centeredLeft = _overlayWindow.Left + (oldWidth - _overlayWindow.Width) / 2.0;
            _overlayWindow.Left = Math.Clamp(centeredLeft, workArea.Left, Math.Max(workArea.Left, workArea.Right - _overlayWindow.Width));
        }

        RegisterHotkeysAndReportConflicts(updated.Hotkeys);
    }

    private void RegisterHotkeysAndReportConflicts(HotkeySettings hotkeys)
    {
        if (_hotkeyManager is null || !_hotkeyManager.IsAttached)
        {
            return;
        }

        var warnings = _hotkeyManager.RegisterAll(hotkeys);
        if (warnings.Count > 0)
        {
            _viewModel?.ShowError(string.Join(" ", warnings));
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _viewModel?.ShowError($"Непередбачена помилка UI: {e.Exception.Message}");
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_isShuttingDown)
        {
            base.OnExit(e);
            return;
        }

        _isShuttingDown = true;

        try
        {
            _hotkeyManager?.Dispose();
        }
        catch
        {
            // Ignore shutdown errors.
        }

        try
        {
            _trayIconService?.Dispose();
        }
        catch
        {
            // Ignore shutdown errors.
        }

        try
        {
            _voicePrepWindow?.Close();
        }
        catch
        {
            // Ignore shutdown errors.
        }

        try
        {
            _settingsWindow?.Close();
        }
        catch
        {
            // Ignore shutdown errors.
        }

        try
        {
            if (_overlayWindow is not null)
            {
                _overlayWindow.AllowRealClose = true;
                _overlayWindow.Close();
            }
        }
        catch
        {
            // Ignore shutdown errors.
        }

        try
        {
            _viewModel?.Dispose();
        }
        catch
        {
            // Ignore shutdown errors.
        }

        if (_orchestrator is not null)
        {
            try
            {
                // Run DisposeAsync on thread pool with a bounded timeout so RAM is purged and WASAPI/native sessions stop cleanly.
                Task.Run(async () => await _orchestrator.DisposeAsync()).Wait(TimeSpan.FromSeconds(4));
            }
            catch
            {
                // Ignore shutdown timeout or disposal errors.
            }
        }

        try
        {
            _voicePrepService?.Dispose();
        }
        catch
        {
            // Ignore shutdown errors.
        }

        try
        {
            _captureExclusionGuard?.Dispose();
        }
        catch
        {
            // Ignore shutdown errors.
        }

        base.OnExit(e);
    }
}
