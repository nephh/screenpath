using System.Runtime.InteropServices;
using static ScreenshotPathClip.Native;

namespace ScreenshotPathClip;

/// <summary>
/// Small "press the shortcut you want" window. Esc cancels, Backspace/Delete means no hotkey.
/// A combination is only accepted if Windows lets us register it, so it can't silently clash
/// with another app's global hotkey.
/// </summary>
internal static unsafe class HotkeyDialog
{
    const string ClassName = "ScreenshotPathClip.HotkeyDialog";
    const string Prompt = "Press the keys you want to use as the on/off shortcut.";
    const string Hint = "Esc = cancel     Backspace = no hotkey";
    const int TestHotkeyId = 99;

    static nint _hwnd, _status, _font, _bigFont;
    static bool _registered;
    static Action<string?>? _done; // null = cancelled, "" = none, otherwise "Ctrl+Alt+X"
    static string? _result;

    public static bool IsOpen => _hwnd != 0;

    public static void Show(string current, Action<string?> done)
    {
        if (_hwnd != 0) { SetForegroundWindow(_hwnd); return; }
        _done = done;
        _result = null;
        nint hInstance = GetModuleHandleW(0);

        if (!_registered)
        {
            fixed (char* cls = ClassName)
            {
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)sizeof(WNDCLASSEXW),
                    lpfnWndProc = &WndProc,
                    hInstance = hInstance,
                    hCursor = LoadCursorW(0, 32512), // IDC_ARROW
                    hbrBackground = COLOR_BTNFACE + 1,
                    lpszClassName = cls,
                };
                RegisterClassExW(&wc);
            }
            _registered = true;
        }

        double scale = GetDpiForSystem() / 96.0;
        int S(double v) => (int)Math.Round(v * scale);
        const uint style = WS_CAPTION | WS_SYSMENU;
        const uint exStyle = WS_EX_TOPMOST | WS_EX_DLGMODALFRAME;
        var rc = new RECT { Right = S(400), Bottom = S(150) };
        AdjustWindowRectEx(&rc, style, 0, exStyle);
        int w = rc.Right - rc.Left, h = rc.Bottom - rc.Top;
        int x = (GetSystemMetrics(0) - w) / 2, y = (GetSystemMetrics(1) - h) / 2;

        _hwnd = CreateWindowExW(exStyle, ClassName, "Set toggle hotkey", style, x, y, w, h, 0, 0, hInstance, 0);
        _font = CreateFontW(-S(13), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        _bigFont = CreateFontW(-S(20), 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");

        nint prompt = CreateWindowExW(0, "STATIC", Prompt, WS_CHILD | WS_VISIBLE | SS_CENTER, S(16), S(14), S(368), S(40), _hwnd, 0, hInstance, 0);
        _status = CreateWindowExW(0, "STATIC", "", WS_CHILD | WS_VISIBLE | SS_CENTER, S(16), S(58), S(368), S(56), _hwnd, 0, hInstance, 0);
        nint hint = CreateWindowExW(0, "STATIC", Hint, WS_CHILD | WS_VISIBLE | SS_CENTER, S(16), S(118), S(368), S(22), _hwnd, 0, hInstance, 0);
        SendMessageW(prompt, WM_SETFONT, _font, 1);
        SendMessageW(hint, WM_SETFONT, _font, 1);
        SendMessageW(_status, WM_SETFONT, _bigFont, 1);
        SetStatus(current.Length > 0 ? $"Current: {current}" : "Current: none");

        ShowWindow(_hwnd, SW_SHOW);
        SetForegroundWindow(_hwnd);
    }

    static void SetStatus(string text) => SetWindowTextW(_status, text);

    static uint CurrentMods()
    {
        uint m = 0;
        if (GetKeyState(VK_CONTROL) < 0) m |= MOD_CONTROL;
        if (GetKeyState(VK_MENU) < 0) m |= MOD_ALT;
        if (GetKeyState(VK_SHIFT) < 0) m |= MOD_SHIFT;
        if (GetKeyState(VK_LWIN) < 0 || GetKeyState(VK_RWIN) < 0) m |= MOD_WIN;
        return m;
    }

    static string ModsText(uint m)
    {
        var parts = new List<string>(4);
        if ((m & MOD_CONTROL) != 0) parts.Add("Ctrl");
        if ((m & MOD_ALT) != 0) parts.Add("Alt");
        if ((m & MOD_SHIFT) != 0) parts.Add("Shift");
        if ((m & MOD_WIN) != 0) parts.Add("Win");
        return string.Join("+", parts);
    }

    static string? KeyName(int vk) =>
        vk is >= 'A' and <= 'Z' or >= '0' and <= '9' ? ((char)vk).ToString()
        : vk is >= 0x70 and <= 0x87 ? $"F{vk - 0x70 + 1}"
        : null;

    static void OnKeyDown(int vk)
    {
        uint mods = CurrentMods();
        if (vk is VK_SHIFT or VK_CONTROL or VK_MENU or VK_LWIN or VK_RWIN or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5)
        {
            SetStatus(ModsText(mods) + " + ...");
            return;
        }
        if (mods == 0 && vk == VK_ESCAPE) { DestroyWindow(_hwnd); return; }
        if (mods == 0 && vk is VK_BACK or VK_DELETE) { _result = ""; DestroyWindow(_hwnd); return; }

        if (mods == MOD_ALT && vk == 0x73) { DestroyWindow(_hwnd); return; } // Alt+F4 closes, never a hotkey

        string? key = KeyName(vk);
        if (key == null) { SetStatus("Use a letter, number or F-key"); return; }
        if (mods == 0) { SetStatus("Add Ctrl, Alt, Shift or Win"); return; }

        string combo = ModsText(mods) + "+" + key;
        if (RegisterHotKey(_hwnd, TestHotkeyId, mods | MOD_NOREPEAT, (uint)vk) == 0)
        {
            SetStatus($"{combo} is taken, try another");
            return;
        }
        UnregisterHotKey(_hwnd, TestHotkeyId);
        _result = combo;
        DestroyWindow(_hwnd);
    }

    [UnmanagedCallersOnly]
    static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            switch (msg)
            {
                case WM_KEYDOWN or WM_SYSKEYDOWN:
                    OnKeyDown((int)wParam);
                    return 0;
                case WM_KEYUP or WM_SYSKEYUP:
                    if (_hwnd != 0 && _status != 0)
                    {
                        uint m = CurrentMods();
                        if (m != 0) SetStatus(ModsText(m) + " + ...");
                    }
                    return 0;
                case WM_SYSCHAR or WM_CHAR:
                    return 0; // swallow, so Alt+key doesn't beep or open the system menu
                case WM_CLOSE:
                    DestroyWindow(hwnd);
                    return 0;
                case WM_DESTROY:
                    _hwnd = 0; _status = 0;
                    DeleteObject(_font); DeleteObject(_bigFont);
                    var done = _done; _done = null;
                    done?.Invoke(_result);
                    return 0;
            }
        }
        catch (Exception e) { Log.Write("hotkey dialog error: " + e); }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }
}
