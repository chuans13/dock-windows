using System.Windows.Input;
using System.Windows.Interop;
using DockWindows.Native;

namespace DockWindows.Services;

public sealed class GlobalHotkeyService : IDisposable
{
    private HwndSource? _source;
    private nint _hWnd;
    private readonly Dictionary<int, Action> _callbacks = new();
    private int _nextId = 9000;

    public bool IsAttached => _source is not null && _hWnd != 0;

    public void Attach(nint hWnd)
    {
        Detach();
        _hWnd = hWnd;
        _source = HwndSource.FromHwnd(hWnd);
        _source?.AddHook(WndProc);
    }

    public void Detach()
    {
        UnregisterAll();
        if (_source is not null)
        {
            _source.RemoveHook(WndProc);
            _source = null;
        }
        _hWnd = 0;
    }

    public bool Register(string hotkeyText, Action callback, out int id, out string? error)
    {
        id = -1;
        error = null;

        if (!TryParseHotkey(hotkeyText, out uint modifiers, out uint vk, out string? parseError))
        {
            error = parseError;
            return false;
        }

        if (_hWnd == 0)
        {
            error = "窗口句柄尚未初始化。";
            return false;
        }

        int newId = _nextId++;
        bool ok = NativeMethods.RegisterHotKey(_hWnd, newId, modifiers | NativeMethods.MOD_NOREPEAT, vk);
        if (!ok)
        {
            error = $"快捷键 \"{hotkeyText}\" 已被其他程序占用。";
            return false;
        }

        _callbacks[newId] = callback;
        id = newId;
        return true;
    }

    public void UnregisterAll()
    {
        if (_hWnd != 0)
        {
            foreach (int id in _callbacks.Keys.ToList())
            {
                NativeMethods.UnregisterHotKey(_hWnd, id);
            }
        }
        _callbacks.Clear();
    }

    public static bool TryParseHotkey(string? text, out uint modifiers, out uint virtualKey, out string? error)
    {
        modifiers = 0;
        virtualKey = 0;
        error = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            error = "快捷键不能为空。";
            return false;
        }

        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            error = "快捷键格式无效。";
            return false;
        }

        Key keyPart = Key.None;
        foreach (string raw in parts)
        {
            string token = raw.Trim();
            switch (token.ToUpperInvariant())
            {
                case "ALT":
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
                    modifiers |= NativeMethods.MOD_WIN;
                    break;
                default:
                    if (keyPart != Key.None)
                    {
                        error = $"不支持多个主键：{token}";
                        return false;
                    }
                    if (!TryParseKeyToken(token, out keyPart))
                    {
                        error = $"无法识别的按键：{token}";
                        return false;
                    }
                    break;
            }
        }

        if (keyPart == Key.None)
        {
            error = "快捷键缺少主键（例如 Space 或 D）。";
            return false;
        }

        if (modifiers == 0)
        {
            error = "全局快捷键至少需要一个修饰键（Alt / Ctrl / Shift / Win）。";
            return false;
        }

        virtualKey = (uint)KeyInterop.VirtualKeyFromKey(keyPart);
        if (virtualKey == 0)
        {
            error = $"按键 \"{keyPart}\" 无法映射到虚拟键码。";
            return false;
        }

        return true;
    }

    public static string FormatHotkey(ModifierKeys mods, Key key)
    {
        var parts = new List<string>(4);
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(FormatKeyName(key));
        return string.Join("+", parts);
    }

    private static bool TryParseKeyToken(string token, out Key key)
    {
        string upper = token.ToUpperInvariant();
        if (upper.Length == 1 && upper[0] is >= 'A' and <= 'Z')
        {
            key = Enum.Parse<Key>(upper);
            return true;
        }
        if (upper.Length == 1 && upper[0] is >= '0' and <= '9')
        {
            key = Enum.Parse<Key>("D" + upper);
            return true;
        }
        return upper switch
        {
            "SPACE" => (key = Key.Space) == Key.Space,
            "TAB" => (key = Key.Tab) == Key.Tab,
            "ENTER" or "RETURN" => (key = Key.Enter) == Key.Enter,
            "ESC" or "ESCAPE" => (key = Key.Escape) == Key.Escape,
            "GRAVE" or "`" or "TILDE" => (key = Key.Oem3) == Key.Oem3,
            _ => Enum.TryParse(token, ignoreCase: true, out key) && key != Key.None
        };
    }

    private static string FormatKeyName(Key key)
    {
        if (key is >= Key.D0 and <= Key.D9)
        {
            return ((int)(key - Key.D0)).ToString();
        }
        return key switch
        {
            Key.Oem3 => "`",
            _ => key.ToString()
        };
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (_callbacks.TryGetValue(id, out var cb))
            {
                handled = true;
                cb.Invoke();
            }
        }
        return 0;
    }

    public void Dispose()
    {
        Detach();
    }
}
