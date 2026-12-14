using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using CheetingBar.App.Win32;
using CheetingBar.Core.Models;
using DrawingColor = System.Drawing.Color;
using DrawingFont = System.Drawing.Font;
using DrawingFontStyle = System.Drawing.FontStyle;
using DrawingPen = System.Drawing.Pen;
using DrawingSolidBrush = System.Drawing.SolidBrush;

namespace CheetingBar.App.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _contextMenu;
    private readonly ToolStripMenuItem _providerItem;
    private readonly ToolStripMenuItem _clickThroughItem;
    private readonly ToolStripMenuItem _pauseItem;
    private readonly Icon _generatedIcon;
    private bool _disposed;

    public TrayIconService()
    {
        _generatedIcon = CreateTrayIcon();
        _contextMenu = new ContextMenuStrip
        {
            ShowImageMargin = false,
            ShowCheckMargin = true
        };
        _contextMenu.HandleCreated += (_, _) => ApplyMenuCaptureExclusion();
        _contextMenu.Opening += (_, _) => ApplyMenuCaptureExclusion();

        var toggleVisibilityItem = new ToolStripMenuItem("Показати / Сховати суфлер")
        {
            Font = new DrawingFont(_contextMenu.Font, DrawingFontStyle.Bold)
        };
        toggleVisibilityItem.Click += (_, _) => ToggleVisibilityRequested?.Invoke();

        var askNowItem = new ToolStripMenuItem("Відповісти зараз");
        askNowItem.Click += (_, _) => AskNowRequested?.Invoke();

        var prepItem = new ToolStripMenuItem("Підготовка до здачі...");
        prepItem.Click += (_, _) => OpenPrepRequested?.Invoke();

        _providerItem = new ToolStripMenuItem("Провайдер: Groq → OpenRouter");
        _providerItem.Click += (_, _) => ToggleProviderRequested?.Invoke();

        _clickThroughItem = new ToolStripMenuItem("Click-Through (перемкнути)");
        _clickThroughItem.Click += (_, _) => ToggleClickThroughRequested?.Invoke();

        _pauseItem = new ToolStripMenuItem("Пауза прослуховування");
        _pauseItem.Click += (_, _) => TogglePauseRequested?.Invoke();

        var newChatItem = new ToolStripMenuItem("Новий чат");
        newChatItem.Click += (_, _) => NewChatRequested?.Invoke();

        var settingsItem = new ToolStripMenuItem("Налаштування...");
        settingsItem.Click += (_, _) => OpenSettingsRequested?.Invoke();

        var authorGitHubItem = new ToolStripMenuItem($"GitHub: {AppLinks.AuthorHandle} ↗");
        authorGitHubItem.Click += (_, _) => OpenAuthorGitHubRequested?.Invoke();

        var exitItem = new ToolStripMenuItem("Вихід");
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        _contextMenu.Items.Add(toggleVisibilityItem);
        _contextMenu.Items.Add(askNowItem);
        _contextMenu.Items.Add(prepItem);
        _contextMenu.Items.Add(_providerItem);
        _contextMenu.Items.Add(new ToolStripSeparator());
        _contextMenu.Items.Add(_clickThroughItem);
        _contextMenu.Items.Add(_pauseItem);
        _contextMenu.Items.Add(newChatItem);
        _contextMenu.Items.Add(new ToolStripSeparator());
        _contextMenu.Items.Add(settingsItem);
        _contextMenu.Items.Add(authorGitHubItem);
        _contextMenu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = _generatedIcon,
            Text = "CheetingBar — Stealth Teleprompter",
            ContextMenuStrip = _contextMenu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => ToggleVisibilityRequested?.Invoke();
    }

    public event Action? ToggleVisibilityRequested;

    public event Action? AskNowRequested;

    public event Action? OpenPrepRequested;

    public event Action? ToggleProviderRequested;

    public event Action? ToggleClickThroughRequested;

    public event Action? TogglePauseRequested;

    public event Action? NewChatRequested;

    public event Action? OpenSettingsRequested;

    public event Action? OpenAuthorGitHubRequested;

    public event Action? ExitRequested;

    public void UpdateState(bool isClickThrough, bool isPaused, LlmProvider provider = LlmProvider.Groq)
    {
        if (_disposed)
        {
            return;
        }

        _clickThroughItem.Checked = isClickThrough;
        _pauseItem.Checked = isPaused;
        _providerItem.Text = provider switch
        {
            LlmProvider.Groq => "Провайдер: Groq ⚡ (перемкнути на OpenRouter)",
            _ => "Провайдер: OpenRouter (перемкнути на Groq ⚡)"
        };
    }

    private static Icon CreateTrayIcon()
    {
        const int size = 32;
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(DrawingColor.Transparent);

            // Dark glass rounded badge background
            using var bgPath = CreateRoundedRectPath(new RectangleF(1.5f, 1.5f, size - 3f, size - 3f), 7.5f);
            using var bgBrush = new LinearGradientBrush(
                new RectangleF(0, 0, size, size),
                DrawingColor.FromArgb(255, 17, 24, 39),
                DrawingColor.FromArgb(255, 11, 16, 28),
                LinearGradientMode.ForwardDiagonal);
            g.FillPath(bgBrush, bgPath);

            // Subtle cyan outer rim
            using var rimPen = new DrawingPen(DrawingColor.FromArgb(230, 56, 189, 248), 1.8f);
            g.DrawPath(rimPen, bgPath);

            // Stylized teleprompter bars (3 crisp horizontal lines + glowing accent dot)
            using var accentBrush = new DrawingSolidBrush(DrawingColor.FromArgb(255, 56, 189, 248));
            using var lineBrush = new DrawingSolidBrush(DrawingColor.FromArgb(240, 241, 245, 249));
            using var dimLineBrush = new DrawingSolidBrush(DrawingColor.FromArgb(185, 148, 163, 184));

            g.FillEllipse(accentBrush, 7f, 8.5f, 4.5f, 4.5f);
            g.FillRectangle(lineBrush, 13.5f, 9.5f, 11.5f, 2.6f);
            g.FillRectangle(lineBrush, 7.5f, 15.2f, 17.5f, 2.6f);
            g.FillRectangle(dimLineBrush, 7.5f, 20.8f, 12.5f, 2.5f);
        }

        var hIcon = bmp.GetHicon();
        try
        {
            using var tempIcon = Icon.FromHandle(hIcon);
            return (Icon)tempIcon.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath CreateRoundedRectPath(RectangleF bounds, float radius)
    {
        var diameter = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    private void ApplyMenuCaptureExclusion()
    {
        if (!_disposed && _contextMenu.IsHandleCreated)
        {
            NativeMethods.ApplyCaptureExclusionToHandle(_contextMenu.Handle);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _contextMenu.Dispose();
        _generatedIcon.Dispose();
    }
}
