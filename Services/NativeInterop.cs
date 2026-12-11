using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace PulseOverlay.Services;

internal static class NativeInterop
{
    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_LAYERED = 0x00080000;
    public const int WS_EX_NOACTIVATE = 0x08000000;

    public const uint LWA_COLORKEY = 0x00000001;
    public const uint LWA_ALPHA = 0x00000002;

    public const int WM_HOTKEY = 0x0312;
    public const int WM_NCHITTEST = 0x0084;
    public const int WM_NCLBUTTONDOWN = 0x00A1;
    public const int HTCAPTION = 2;
    public const int HTLEFT = 10;
    public const int HTRIGHT = 11;
    public const int HTTOP = 12;
    public const int HTTOPLEFT = 13;
    public const int HTTOPRIGHT = 14;
    public const int HTBOTTOM = 15;
    public const int HTBOTTOMLEFT = 16;
    public const int HTBOTTOMRIGHT = 17;

    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    public const int DWMWCP_ROUND = 2;

    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_WIN = 0x0008;
    public const uint MOD_NOREPEAT = 0x4000;

    public const int VK_MENU = 0x12;

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    public static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    public const uint GW_OWNER = 4;

    public static bool IsWindowOwnedOrChild(IntPtr rootHandle, IntPtr targetHwnd)
    {
        if (rootHandle == IntPtr.Zero || targetHwnd == IntPtr.Zero) return false;
        if (targetHwnd == rootHandle || IsChild(rootHandle, targetHwnd)) return true;
        IntPtr cur = targetHwnd;
        for (int i = 0; i < 8 && cur != IntPtr.Zero; i++)
        {
            IntPtr owner = GetWindow(cur, GW_OWNER);
            if (owner == IntPtr.Zero) break;
            if (owner == rootHandle || IsChild(rootHandle, owner)) return true;
            cur = owner;
        }
        return false;
    }

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void EnableRoundedDarkWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            int dark = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            int round = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        }
        catch { }
    }

    public static bool IsAltPressed() => (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;

    public static uint ToWin32Color(Color c) => (uint)(c.R | (c.G << 8) | (c.B << 16));

    public static void ApplyOverlayStyle(IntPtr hwnd, Color colorKey, double opacity, bool clickThrough)
    {
        if (hwnd == IntPtr.Zero) return;
        int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
        int target = ex | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        if (clickThrough)
            target |= WS_EX_TRANSPARENT;
        else
            target &= ~WS_EX_TRANSPARENT;

        if (target != ex)
            SetWindowLong(hwnd, GWL_EXSTYLE, target);

        byte alpha = (byte)Math.Clamp((int)Math.Round(opacity * 255.0), 30, 255);
        SetLayeredWindowAttributes(hwnd, ToWin32Color(colorKey), alpha, LWA_COLORKEY | LWA_ALPHA);
    }

    public static bool TryParseHotkey(string? combo, out uint modifiers, out uint vk)
    {
        modifiers = MOD_NOREPEAT;
        vk = 0;
        if (string.IsNullOrWhiteSpace(combo)) return false;

        string[] parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string raw in parts)
        {
            string p = raw.Trim();
            switch (p.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    modifiers |= MOD_CONTROL;
                    break;
                case "alt":
                    modifiers |= MOD_ALT;
                    break;
                case "shift":
                    modifiers |= MOD_SHIFT;
                    break;
                case "win":
                case "meta":
                    modifiers |= MOD_WIN;
                    break;
                default:
                    if (vk != 0) return false;
                    vk = MapKeyName(p);
                    if (vk == 0) return false;
                    break;
            }
        }
        return vk != 0;
    }

    /// <summary>
    /// Normalizes saved hotkey combos (including recovering accidentally captured Russian layout keys like 'Ctrl+Alt+О' -> 'Ctrl+Alt+O').
    /// </summary>
    public static string NormalizeHotkeyCombo(string? combo)
    {
        if (string.IsNullOrWhiteSpace(combo)) return "";
        string[] parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var mods = new List<string>();
        string keyPart = "";

        foreach (string raw in parts)
        {
            string low = raw.Trim().ToLowerInvariant();
            switch (low)
            {
                case "ctrl":
                case "control":
                    if (!mods.Contains("Ctrl")) mods.Add("Ctrl");
                    break;
                case "alt":
                    if (!mods.Contains("Alt")) mods.Add("Alt");
                    break;
                case "shift":
                    if (!mods.Contains("Shift")) mods.Add("Shift");
                    break;
                case "win":
                case "meta":
                    if (!mods.Contains("Win")) mods.Add("Win");
                    break;
                default:
                    keyPart = MapRussianKeyToLatin(raw.Trim());
                    break;
            }
        }

        if (string.IsNullOrEmpty(keyPart)) return combo.Trim();
        if (keyPart.Length == 1 && char.IsLetter(keyPart[0]))
            keyPart = char.ToUpperInvariant(keyPart[0]).ToString();
        mods.Add(keyPart);
        return string.Join('+', mods);
    }

    private static string MapRussianKeyToLatin(string key)
    {
        if (key.Length != 1) return key;
        return char.ToLowerInvariant(key[0]) switch
        {
            'ф' => "A", 'и' => "B", 'с' => "C", 'в' => "D", 'у' => "E", 'а' => "F",
            'п' => "G", 'р' => "H", 'ш' => "I", 'о' => "O", 'л' => "K", 'д' => "L",
            'ь' => "M", 'т' => "N", 'щ' => "O", 'з' => "P", 'й' => "Q", 'к' => "R",
            'ы' => "S", 'е' => "T", 'г' => "U", 'м' => "V", 'ц' => "W", 'ч' => "X",
            'н' => "Y", 'я' => "Z", 'ж' => ";", 'э' => "'", 'б' => ",", 'ю' => ".",
            'х' => "[", 'ъ' => "]", 'ё' => "`",
            _ => key
        };
    }

    private static uint MapKeyName(string key)
    {
        key = MapRussianKeyToLatin(key);
        string low = key.ToLowerInvariant();
        if (low == "space") return (uint)Keys.Space;
        if (low is "enter" or "return") return (uint)Keys.Return;
        if (low is "esc" or "escape") return (uint)Keys.Escape;
        if (low == "tab") return (uint)Keys.Tab;
        if (low is "backspace" or "back") return (uint)Keys.Back;
        if (low is "left" or "arrowleft") return (uint)Keys.Left;
        if (low is "right" or "arrowright") return (uint)Keys.Right;
        if (low is "up" or "arrowup") return (uint)Keys.Up;
        if (low is "down" or "arrowdown") return (uint)Keys.Down;
        if (low == "insert") return (uint)Keys.Insert;
        if (low is "delete" or "del") return (uint)Keys.Delete;
        if (low == "home") return (uint)Keys.Home;
        if (low == "end") return (uint)Keys.End;
        if (low == "pageup") return (uint)Keys.PageUp;
        if (low == "pagedown") return (uint)Keys.PageDown;
        if (low is "minus" or "-") return (uint)Keys.OemMinus;
        if (low is "plus" or "=" or "equal") return (uint)Keys.Oemplus;
        if (low is "[" or "bracketleft") return (uint)Keys.OemOpenBrackets;
        if (low is "]" or "bracketright") return (uint)Keys.OemCloseBrackets;
        if (low is "`" or "backquote") return (uint)Keys.Oemtilde;
        if (low is ";" or "semicolon") return (uint)Keys.OemSemicolon;
        if (low is "'" or "quote") return (uint)Keys.OemQuotes;
        if (low is "," or "comma") return (uint)Keys.Oemcomma;
        if (low is "." or "period") return (uint)Keys.OemPeriod;
        if (low is "/" or "slash") return (uint)Keys.OemQuestion;
        if (low is "\\" or "backslash") return (uint)Keys.OemPipe;
        if (low is "mediaplaypause") return (uint)Keys.MediaPlayPause;
        if (low is "medianexttrack") return (uint)Keys.MediaNextTrack;
        if (low is "mediaprevioustrack") return (uint)Keys.MediaPreviousTrack;

        if (key.Length == 1 && char.IsDigit(key[0]))
            return (uint)((int)Keys.D0 + (key[0] - '0'));
        if (key.Length == 1 && char.IsLetter(key[0]))
            return (uint)char.ToUpperInvariant(key[0]);

        if (Enum.TryParse<Keys>(key, ignoreCase: true, out var parsed))
            return (uint)parsed;

        return 0;
    }

    /// <summary>Loads the embedded PulseOverlay icon cleanly (works inside single-file publish builds too).</summary>
    public static Icon? LoadAppIcon(Size? desiredSize = null)
    {
        try
        {
            using var stream = typeof(NativeInterop).Assembly.GetManifestResourceStream("PulseOverlay.app.ico");
            if (stream != null)
            {
                if (desiredSize.HasValue)
                {
                    using var baseIcon = new Icon(stream);
                    return new Icon(baseIcon, desiredSize.Value);
                }
                return new Icon(stream);
            }
        }
        catch { }

        try
        {
            string? exe = Application.ExecutablePath;
            if (!string.IsNullOrWhiteSpace(exe) && System.IO.File.Exists(exe))
                return Icon.ExtractAssociatedIcon(exe);
        }
        catch { }

        return null;
    }
}
