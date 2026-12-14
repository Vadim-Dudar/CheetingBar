using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace CheetingBar.App.Win32;

/// <summary>
/// Installs a process-scoped WinEvent hook so every top-level window created or shown
/// by this process (including WPF ComboBox/ToolTip/ContextMenu popups and WinForms menus)
/// automatically receives WDA_EXCLUDEFROMCAPTURE.
/// </summary>
public sealed class CaptureExclusionGuard : IDisposable
{
    private readonly NativeMethods.WinEventDelegate _winEventProc;
    private IntPtr _hookHandle;
    private bool _disposed;

    public CaptureExclusionGuard()
    {
        _winEventProc = OnWinEvent;
        _hookHandle = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_OBJECT_CREATE,
            NativeMethods.EVENT_OBJECT_SHOW,
            IntPtr.Zero,
            _winEventProc,
            (uint)Environment.ProcessId,
            0,
            NativeMethods.WINEVENT_OUTOFCONTEXT);
    }

    public bool IsActive => !_disposed && _hookHandle != IntPtr.Zero;

    public static bool ApplyToVisualPopup(Visual? visual)
    {
        if (visual is null)
        {
            return false;
        }

        if (PresentationSource.FromVisual(visual) is not HwndSource hwndSource || hwndSource.Handle == IntPtr.Zero)
        {
            return false;
        }

        return NativeMethods.ApplyCaptureExclusionToHandle(hwndSource.Handle, applyToolWindow: false);
    }

    private static void OnWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (eventType != NativeMethods.EVENT_OBJECT_CREATE && eventType != NativeMethods.EVENT_OBJECT_SHOW)
        {
            return;
        }

        if (hwnd == IntPtr.Zero
            || idObject != NativeMethods.OBJID_WINDOW
            || idChild != NativeMethods.CHILDID_SELF)
        {
            return;
        }

        try
        {
            if (NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT) == hwnd)
            {
                NativeMethods.ApplyCaptureExclusionToHandle(hwnd, applyToolWindow: false);
            }
        }
        catch
        {
            // Never let exceptions unwind across a native WinEvent callback boundary.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_hookHandle != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }

        GC.KeepAlive(_winEventProc);
    }
}
