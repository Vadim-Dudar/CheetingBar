using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using CheetingBar.Core.Models;

namespace CheetingBar.App.Win32;

public enum HotkeyAction
{
    Ask,
    ToggleVisibility,
    ToggleClickThrough,
    CycleMode,
    NewChat,
    TogglePause,
    ScrollUp,
    ScrollDown
}

public sealed class GlobalHotkeyManager : IDisposable
{
    private const int BaseHotkeyId = 0x5C00;

    private readonly Dictionary<int, HotkeyAction> _registeredIds = new();
    private IntPtr _hwnd;
    private HwndSource? _hwndSource;
    private bool _disposed;

    public event Action<HotkeyAction>? HotkeyPressed;

    public IReadOnlyList<string> LastWarnings { get; private set; } = Array.Empty<string>();

    public bool IsAttached => _hwnd != IntPtr.Zero && _hwndSource is not null;

    public void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        ObjectDisposedException.ThrowIf(_disposed, this);

        DetachHook();

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException("Window handle is not initialized. Call Attach inside or after SourceInitialized.");
        }

        _hwnd = hwnd;
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);
    }

    public IReadOnlyList<string> RegisterAll(HotkeySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);

        UnregisterAll();

        var warnings = new List<string>();
        if (_hwnd == IntPtr.Zero)
        {
            warnings.Add("Вікно ще не ініціалізовано для реєстрації гарячих клавіш.");
            LastWarnings = warnings;
            return warnings;
        }

        var bindings = new (HotkeyAction Action, string? Spec, string Label, bool AllowRepeat)[]
        {
            (HotkeyAction.Ask, settings.Ask, "Відповісти", false),
            (HotkeyAction.ToggleVisibility, settings.ToggleVisibility, "Показати/Сховати", false),
            (HotkeyAction.ToggleClickThrough, settings.ToggleClickThrough, "Click-Through", false),
            (HotkeyAction.CycleMode, settings.CycleMode, "Режим", false),
            (HotkeyAction.NewChat, settings.NewChat, "Новий чат", false),
            (HotkeyAction.TogglePause, settings.TogglePause, "Пауза", false),
            (HotkeyAction.ScrollUp, settings.ScrollUp, "Скрол вгору", true),
            (HotkeyAction.ScrollDown, settings.ScrollDown, "Скрол вниз", true)
        };

        for (var i = 0; i < bindings.Length; i++)
        {
            var (action, spec, label, allowRepeat) = bindings[i];
            if (string.IsNullOrWhiteSpace(spec))
            {
                continue;
            }

            if (!TryParseHotkey(spec, out var modifiers, out var virtualKey))
            {
                warnings.Add($"Некоректна комбінація «{spec}» ({label}).");
                continue;
            }

            var finalModifiers = allowRepeat
                ? modifiers
                : modifiers | NativeMethods.MOD_NOREPEAT;

            var id = BaseHotkeyId + i + 1;
            var ok = NativeMethods.RegisterHotKey(_hwnd, id, finalModifiers, virtualKey);
            if (!ok)
            {
                warnings.Add($"Комбінація «{spec}» ({label}) зайнята іншою програмою.");
                continue;
            }

            _registeredIds[id] = action;
        }

        LastWarnings = warnings;
        return warnings;
    }

    public void UnregisterAll()
    {
        if (_hwnd == IntPtr.Zero || _registeredIds.Count == 0)
        {
            _registeredIds.Clear();
            return;
        }

        foreach (var id in _registeredIds.Keys)
        {
            NativeMethods.UnregisterHotKey(_hwnd, id);
        }

        _registeredIds.Clear();
    }

    public static bool TryParseHotkey(string? hotkeyText, out uint modifiers, out uint virtualKey)
    {
        modifiers = NativeMethods.MOD_NONE;
        virtualKey = 0;

        if (string.IsNullOrWhiteSpace(hotkeyText))
        {
            return false;
        }

        var trimmed = hotkeyText.Trim();

        // Handle literal "+" key tokens like "NumPad+", "Num+", "+", "Ctrl+NumPad+" before splitting on '+'
        var normalizedForSplit = trimmed;
        if (normalizedForSplit.EndsWith("NumPad+", StringComparison.OrdinalIgnoreCase))
        {
            normalizedForSplit = normalizedForSplit[..^7] + "NumPadAdd";
        }
        else if (normalizedForSplit.EndsWith("Num+", StringComparison.OrdinalIgnoreCase))
        {
            normalizedForSplit = normalizedForSplit[..^4] + "NumPadAdd";
        }
        else if (normalizedForSplit.Equals("+", StringComparison.Ordinal))
        {
            normalizedForSplit = "Plus";
        }
        else if (normalizedForSplit.EndsWith("++", StringComparison.Ordinal))
        {
            normalizedForSplit = normalizedForSplit[..^1] + "Plus";
        }

        var parts = normalizedForSplit
            .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (parts.Length == 0)
        {
            return false;
        }

        string? keyToken = null;
        foreach (var rawPart in parts)
        {
            var token = rawPart.Trim();
            if (string.IsNullOrEmpty(token))
            {
                continue;
            }

            switch (token.ToUpperInvariant())
            {
                case "ALT":
                case "MENU":
                    modifiers |= NativeMethods.MOD_ALT;
                    break;
                case "CTRL":
                case "CONTROL":
                    modifiers |= NativeMethods.MOD_CONTROL;
                    break;
                case "SHIFT":
                    modifiers |= NativeMethods.MOD_SHIFT;
                    break;
                case "WIN":
                case "WINDOWS":
                case "META":
                case "SUPER":
                    modifiers |= NativeMethods.MOD_WIN;
                    break;
                default:
                    if (keyToken is not null)
                    {
                        return false;
                    }

                    keyToken = token;
                    break;
            }
        }

        if (string.IsNullOrEmpty(keyToken))
        {
            return false;
        }

        if (!TryResolveVirtualKey(keyToken, out virtualKey))
        {
            return false;
        }

        return virtualKey != 0;
    }

    private static bool TryResolveVirtualKey(string token, out uint vk)
    {
        vk = 0;
        var upper = token.ToUpperInvariant();

        // Single A-Z or 0-9 character
        if (upper.Length == 1)
        {
            var c = upper[0];
            if (c is >= 'A' and <= 'Z')
            {
                vk = c;
                return true;
            }

            if (c is >= '0' and <= '9')
            {
                vk = c;
                return true;
            }
        }

        // Common friendly aliases (including one-hand Numpad keys)
        var mappedKey = upper switch
        {
            "NUM0" or "NUMPAD0" => Key.NumPad0,
            "NUM1" or "NUMPAD1" => Key.NumPad1,
            "NUM2" or "NUMPAD2" => Key.NumPad2,
            "NUM3" or "NUMPAD3" => Key.NumPad3,
            "NUM4" or "NUMPAD4" => Key.NumPad4,
            "NUM5" or "NUMPAD5" => Key.NumPad5,
            "NUM6" or "NUMPAD6" => Key.NumPad6,
            "NUM7" or "NUMPAD7" => Key.NumPad7,
            "NUM8" or "NUMPAD8" => Key.NumPad8,
            "NUM9" or "NUMPAD9" => Key.NumPad9,
            "NUM." or "NUMPAD." or "NUMPADDECIMAL" or "DECIMAL" or "NUMPADDOT" or "NUMPADCOMMA" => Key.Decimal,
            "NUM+" or "NUMPAD+" or "NUMPADADD" or "ADD" or "NUMPADPLUS" => Key.Add,
            "NUM-" or "NUMPAD-" or "NUMPADSUBTRACT" or "SUBTRACT" or "NUMPADMINUS" => Key.Subtract,
            "NUM*" or "NUMPAD*" or "NUMPADMULTIPLY" or "MULTIPLY" => Key.Multiply,
            "NUM/" or "NUMPAD/" or "NUMPADDIVIDE" or "DIVIDE" => Key.Divide,
            "SPACE" or "SPACEBAR" => Key.Space,
            "ENTER" or "RETURN" => Key.Return,
            "ESC" or "ESCAPE" => Key.Escape,
            "TAB" => Key.Tab,
            "BACKSPACE" or "BKSP" or "BACK" => Key.Back,
            "DEL" or "DELETE" => Key.Delete,
            "INS" or "INSERT" => Key.Insert,
            "HOME" => Key.Home,
            "END" => Key.End,
            "PGUP" or "PAGEUP" => Key.PageUp,
            "PGDN" or "PAGEDOWN" => Key.PageDown,
            "UP" or "UPARROW" => Key.Up,
            "DOWN" or "DOWNARROW" => Key.Down,
            "LEFT" or "LEFTARROW" => Key.Left,
            "RIGHT" or "RIGHTARROW" => Key.Right,
            "PLUS" or "=" => Key.OemPlus,
            "MINUS" or "-" => Key.OemMinus,
            "`" or "~" or "TILDE" or "GRAVE" => Key.Oem3,
            "[" => Key.OemOpenBrackets,
            "]" => Key.OemCloseBrackets,
            ";" => Key.OemSemicolon,
            "'" => Key.OemQuotes,
            "," => Key.OemComma,
            "." => Key.OemPeriod,
            "/" => Key.OemQuestion,
            "\\" => Key.OemPipe,
            _ => Key.None
        };

        if (mappedKey == Key.None && !Enum.TryParse(token, ignoreCase: true, out mappedKey))
        {
            return false;
        }

        if (mappedKey == Key.None)
        {
            return false;
        }

        var rawVk = KeyInterop.VirtualKeyFromKey(mappedKey);
        if (rawVk <= 0)
        {
            return false;
        }

        vk = (uint)rawVk;
        return true;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY)
        {
            var id = wParam.ToInt32();
            if (_registeredIds.TryGetValue(id, out var action))
            {
                handled = true;
                HotkeyPressed?.Invoke(action);
            }
        }

        return IntPtr.Zero;
    }

    private void DetachHook()
    {
        UnregisterAll();

        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }

        _hwnd = IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DetachHook();
    }
}
