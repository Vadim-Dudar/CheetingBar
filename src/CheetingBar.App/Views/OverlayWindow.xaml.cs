using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CheetingBar.App.Rendering;
using CheetingBar.App.ViewModels;
using CheetingBar.App.Win32;
using CheetingBar.Core.Models;
using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace CheetingBar.App.Views;

public partial class OverlayWindow : Window
{
    private const long StreamingRenderThrottleMs = 33; // ~30 fps cap for 500-1000 tok/s Groq streaming

    private readonly MainViewModel _viewModel;
    private readonly DispatcherTimer _streamRenderTimer;
    private ScrollViewer? _scrollViewer;
    private double _desiredScrollOffset;
    private bool _isUpdatingDocument;
    private bool _resetScrollOnNextRender;
    private int _lastMarkdownLength;
    private string _lastMarkdownPrefix = string.Empty;
    private bool _wasStreaming;
    private bool _renderScheduled;
    private bool _pendingThrottledRender;
    private long _lastRenderTicks;

    public OverlayWindow(MainViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = _viewModel;

        InitializeComponent();

        _streamRenderTimer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(StreamingRenderThrottleMs)
        };
        _streamRenderTimer.Tick += OnStreamRenderTimerTick;

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.ClickThroughChanged += OnClickThroughChanged;
        _viewModel.PrepPanelOpened += OnPrepPanelOpened;
    }

    public event Action<OverlayWindow>? SourceReady;

    public bool AllowRealClose { get; set; }

    public void ApplyLayoutFromSettings(AppSettings settings, bool resetPosition = true)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var workArea = SystemParameters.WorkArea;
        var targetWidth = Math.Clamp(workArea.Width * settings.OverlayWidthPercent, 440.0, 760.0);
        var targetHeight = Math.Clamp(settings.OverlayHeightPx, 240.0, Math.Max(300.0, workArea.Height - 40.0));

        Width = targetWidth;
        Height = targetHeight;

        if (resetPosition)
        {
            Left = workArea.Left + (workArea.Width - Width) / 2.0;
            Top = workArea.Top + 6.0;
        }
    }

    public void ScrollBy(double deltaPixels)
    {
        EnsureScrollViewer();
        if (_scrollViewer is null)
        {
            return;
        }

        var nextOffset = Math.Clamp(
            _scrollViewer.VerticalOffset + deltaPixels,
            0.0,
            _scrollViewer.ScrollableHeight);

        _desiredScrollOffset = nextOffset;
        _scrollViewer.ScrollToVerticalOffset(nextOffset);
    }

    public void ToggleVisibility()
    {
        if (IsVisible)
        {
            Hide();
        }
        else
        {
            Show();
            // Re-assert capture exclusion and click-through flags when shown again.
            NativeMethods.ApplyCaptureExclusion(this);
            NativeMethods.SetClickThrough(this, _viewModel.IsClickThrough);
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        NativeMethods.ApplyCaptureExclusion(this);
        NativeMethods.SetClickThrough(this, _viewModel.IsClickThrough);

        SourceReady?.Invoke(this);
    }

    protected override void OnClosed(EventArgs e)
    {
        _streamRenderTimer.Stop();
        _streamRenderTimer.Tick -= OnStreamRenderTimerTick;

        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.ClickThroughChanged -= OnClickThroughChanged;
        _viewModel.PrepPanelOpened -= OnPrepPanelOpened;

        if (_scrollViewer is not null)
        {
            _scrollViewer.ScrollChanged -= OnViewerScrollChanged;
        }

        base.OnClosed(e);
    }

    private void TeleprompterViewer_Loaded(object sender, RoutedEventArgs e)
    {
        EnsureScrollViewer();
        RenderMarkdownImmediate(scrollToTopOnInitial: true);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.AnswerMarkdown) or nameof(MainViewModel.OverlayFontSize))
        {
            ScheduleMarkdownRender(forceImmediate: !_viewModel.IsStreaming);
        }
        else if (e.PropertyName == nameof(MainViewModel.IsStreaming))
        {
            if (_viewModel.IsStreaming && !_wasStreaming)
            {
                _resetScrollOnNextRender = true;
            }

            _wasStreaming = _viewModel.IsStreaming;

            if (!_viewModel.IsStreaming && _pendingThrottledRender)
            {
                ScheduleMarkdownRender(forceImmediate: true);
            }
        }
    }

    private void OnClickThroughChanged(bool enabled)
    {
        NativeMethods.SetClickThrough(this, enabled);
    }

    private void OnPrepPanelOpened()
    {
        if (!IsVisible)
        {
            ToggleVisibility();
        }

        Activate();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            PrepTopicBox.Focus();
            PrepTopicBox.CaretIndex = PrepTopicBox.Text.Length;
        });
    }

    private void ImportPrepFileButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Вибрати файл конспекту або опису для підготовки",
            Filter = "Текстові файли та код|*.txt;*.md;*.markdown;*.cs;*.py;*.js;*.ts;*.java;*.cpp;*.h;*.sql;*.json;*.yaml;*.yml|Усі файли|*.*",
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var info = new FileInfo(dialog.FileName);
            if (info.Length > 256 * 1024)
            {
                _viewModel.ShowError("Файл занадто великий для контексту (> 256 КБ). Вибери коротший конспект або скопіюй потрібні фрагменти.");
                return;
            }

            var content = File.ReadAllText(dialog.FileName, Encoding.UTF8);
            var header = $"[{Path.GetFileName(dialog.FileName)}]\n";
            _viewModel.AppendImportedPrepText(header + content);
            Activate();
            PrepTopicBox.Focus();
        }
        catch (Exception ex)
        {
            _viewModel.ShowError($"Не вдалося прочитати файл: {ex.Message}");
        }
    }

    private void OnStreamRenderTimerTick(object? sender, EventArgs e)
    {
        _streamRenderTimer.Stop();
        if (_pendingThrottledRender)
        {
            _pendingThrottledRender = false;
            RenderMarkdownImmediate(scrollToTopOnInitial: false);
        }
    }

    private void ScheduleMarkdownRender(bool forceImmediate = false)
    {
        var now = Environment.TickCount64;
        var currentLength = (_viewModel.AnswerMarkdown ?? string.Empty).Length;
        var isFirstChunkOfNewAnswer = currentLength + 16 < _lastMarkdownLength || _lastMarkdownLength == 0;

        if (!forceImmediate &&
            !isFirstChunkOfNewAnswer &&
            _viewModel.IsStreaming &&
            (now - _lastRenderTicks) < StreamingRenderThrottleMs)
        {
            _pendingThrottledRender = true;
            if (!_streamRenderTimer.IsEnabled)
            {
                _streamRenderTimer.Start();
            }

            return;
        }

        _pendingThrottledRender = false;
        _streamRenderTimer.Stop();

        if (_renderScheduled)
        {
            return;
        }

        _renderScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            _renderScheduled = false;
            RenderMarkdownImmediate(scrollToTopOnInitial: false);
        });
    }

    private void RenderMarkdownImmediate(bool scrollToTopOnInitial)
    {
        _lastRenderTicks = Environment.TickCount64;
        EnsureScrollViewer();

        var markdown = _viewModel.AnswerMarkdown ?? string.Empty;
        var previousLength = _lastMarkdownLength;
        var isNewShorterContent = markdown.Length + 16 < previousLength;
        var prefixMismatch = _lastMarkdownPrefix.Length > 0
            && !markdown.StartsWith(_lastMarkdownPrefix, StringComparison.Ordinal);
        var isNewAnswer = scrollToTopOnInitial
            || _resetScrollOnNextRender
            || isNewShorterContent
            || prefixMismatch;

        _resetScrollOnNextRender = false;
        _lastMarkdownLength = markdown.Length;
        _lastMarkdownPrefix = markdown.Length <= 24 ? markdown : markdown[..24];

        if (isNewAnswer)
        {
            _desiredScrollOffset = 0.0;
        }
        else if (_scrollViewer is not null && !_isUpdatingDocument)
        {
            _desiredScrollOffset = _scrollViewer.VerticalOffset;
        }

        _isUpdatingDocument = true;
        try
        {
            TeleprompterViewer.Document = MarkdownFlowRenderer.Render(markdown, _viewModel.OverlayFontSize);
        }
        finally
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                EnsureScrollViewer();
                if (_scrollViewer is not null)
                {
                    if (isNewAnswer || _desiredScrollOffset <= 0.0)
                    {
                        _scrollViewer.ScrollToHome();
                    }
                    else
                    {
                        _scrollViewer.ScrollToVerticalOffset(
                            Math.Min(_desiredScrollOffset, _scrollViewer.ScrollableHeight));
                    }
                }

                _isUpdatingDocument = false;
            });
        }
    }

    private void EnsureScrollViewer()
    {
        if (_scrollViewer is not null)
        {
            return;
        }

        _scrollViewer = FindVisualChild<ScrollViewer>(TeleprompterViewer);
        if (_scrollViewer is not null)
        {
            _scrollViewer.ScrollChanged += OnViewerScrollChanged;
        }
    }

    private void OnViewerScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_isUpdatingDocument || _scrollViewer is null)
        {
            return;
        }

        _desiredScrollOffset = _scrollViewer.VerticalOffset;
    }

    private void TopBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel.IsClickThrough || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        // Do not hijack clicks on interactive buttons inside the top bar.
        if (e.OriginalSource is DependencyObject source && HasAncestor<ButtonBase>(source))
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // Ignore transient drag errors when mouse button was already released.
        }
    }

    private void ResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_viewModel.IsClickThrough)
        {
            return;
        }

        Width = Math.Clamp(Width + e.HorizontalChange, MinWidth, MaxWidth);
        Height = Math.Clamp(Height + e.VerticalChange, MinHeight, MaxHeight);
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!AllowRealClose)
        {
            e.Cancel = true;
            Hide();
        }
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typedChild)
            {
                return typedChild;
            }

            var nested = FindVisualChild<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private static bool HasAncestor<T>(DependencyObject element) where T : DependencyObject
    {
        var current = element;
        while (current is not null)
        {
            if (current is T)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }
}
