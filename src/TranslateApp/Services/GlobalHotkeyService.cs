using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace AgyTranslate.Services;

public sealed class GlobalHotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000;

    private const int IdTextHotkey = 9001;
    private const int IdScreenshotHotkey = 9002;

    private HwndSource? _hwndSource;
    private bool _textRegistered;
    private bool _screenshotRegistered;

    public event Action? TextHotkeyPressed;
    public event Action? ScreenshotHotkeyPressed;

    public void Initialize()
    {
        if (_hwndSource != null) return;

        var parameters = new HwndSourceParameters("AgyTranslateHotkeySink")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ParentWindow = new IntPtr(-3) // HWND_MESSAGE
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);
    }

    public (bool TextOk, bool ScreenshotOk, string? ErrorMessage) RegisterHotkeys(string textCombo, string screenshotCombo)
    {
        Initialize();
        UnregisterAll();

        var errors = new List<string>();
        var hwnd = _hwndSource!.Handle;

        var textOk = TryParseHotkey(textCombo, out var tMod, out var tVk);
        if (!textOk)
        {
            errors.Add($"无效的划词快捷键：{textCombo}");
        }
        else
        {
            _textRegistered = RegisterHotKey(hwnd, IdTextHotkey, tMod | ModNoRepeat, tVk);
            textOk = _textRegistered;
            if (!textOk) errors.Add($"划词快捷键 {textCombo} 注册失败（可能已被其他软件占用）");
        }

        var shotOk = TryParseHotkey(screenshotCombo, out var sMod, out var sVk);
        if (!shotOk)
        {
            errors.Add($"无效的截图快捷键：{screenshotCombo}");
        }
        else
        {
            _screenshotRegistered = RegisterHotKey(hwnd, IdScreenshotHotkey, sMod | ModNoRepeat, sVk);
            shotOk = _screenshotRegistered;
            if (!shotOk) errors.Add($"截图快捷键 {screenshotCombo} 注册失败（可能已被其他软件占用）");
        }

        return (textOk, shotOk, errors.Count > 0 ? string.Join("；", errors) : null);
    }

    public void UnregisterAll()
    {
        if (_hwndSource == null) return;
        var hwnd = _hwndSource.Handle;
        if (_textRegistered)
        {
            UnregisterHotKey(hwnd, IdTextHotkey);
            _textRegistered = false;
        }
        if (_screenshotRegistered)
        {
            UnregisterHotKey(hwnd, IdScreenshotHotkey);
            _screenshotRegistered = false;
        }
    }

    public static bool TryParseHotkey(string combo, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0;
        virtualKey = 0;
        if (string.IsNullOrWhiteSpace(combo)) return false;

        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 1) return false;

        Key key = Key.None;
        foreach (var raw in parts)
        {
            var part = raw.ToUpperInvariant();
            switch (part)
            {
                case "CTRL":
                case "CONTROL":
                    modifiers |= ModControl;
                    break;
                case "ALT":
                    modifiers |= ModAlt;
                    break;
                case "SHIFT":
                    modifiers |= ModShift;
                    break;
                case "WIN":
                case "WINDOWS":
                    modifiers |= ModWin;
                    break;
                case "PRINTSCREEN":
                case "PRTSC":
                case "SNAPSHOT":
                    key = Key.Snapshot;
                    break;
                case "SCROLLLOCK":
                case "SCROLL":
                    key = Key.Scroll;
                    break;
                case "PAUSE":
                case "BREAK":
                    key = Key.Pause;
                    break;
                case "INS":
                case "INSERT":
                    key = Key.Insert;
                    break;
                case "NUMPAD*" or "MULTIPLY":
                    key = Key.Multiply;
                    break;
                case "NUMPAD/" or "DIVIDE":
                    key = Key.Divide;
                    break;
                case "NUMPAD-" or "SUBTRACT":
                    key = Key.Subtract;
                    break;
                case "NUMPAD+" or "ADD":
                    key = Key.Add;
                    break;
                default:
                    if (!Enum.TryParse<Key>(raw, true, out key))
                    {
                        if (raw.Length == 1 && char.IsDigit(raw[0]))
                            Enum.TryParse("D" + raw, out key);
                        else
                            return false;
                    }
                    break;
            }
        }

        if (key == Key.None) return false;
        if (modifiers == 0 && !IsAllowedSingleKey(key)) return false;

        virtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);
        return virtualKey != 0;
    }

    public static bool IsAllowedSingleKey(Key key)
    {
        if (key >= Key.F1 && key <= Key.F24) return true;
        return key is Key.Insert
            or Key.Pause
            or Key.Scroll
            or Key.Snapshot
            or Key.Apps
            or Key.Multiply
            or Key.Divide
            or Key.Subtract
            or Key.Add;
    }

    public static string FormatHotkey(ModifierKeys mods, Key key)
    {
        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");

        var keyName = key switch
        {
            Key.Snapshot => "PrintScreen",
            Key.Scroll => "ScrollLock",
            Key.Pause => "Pause",
            Key.Insert => "Insert",
            _ => key.ToString()
        };

        if (keyName.Length == 2 && keyName[0] == 'D' && char.IsDigit(keyName[1]))
            keyName = keyName[1].ToString();

        parts.Add(keyName);
        return string.Join("+", parts);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey)
        {
            var id = wParam.ToInt32();
            if (id == IdTextHotkey)
            {
                handled = true;
                TextHotkeyPressed?.Invoke();
            }
            else if (id == IdScreenshotHotkey)
            {
                handled = true;
                ScreenshotHotkeyPressed?.Invoke();
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        UnregisterAll();
        if (_hwndSource != null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
            _hwndSource = null;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
