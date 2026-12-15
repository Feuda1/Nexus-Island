using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace NexusIsland.Platform;

/// <summary>Win32 interop: window styles, global hotkeys, fullscreen detection.</summary>
internal static class Win32
{
    public const int WS_EX_NOACTIVATE = 0x08000000;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int GWL_EXSTYLE = -20;

    /// <summary>WM_HOTKEY = 0x0312. Hotkey ids used by the shell.</summary>
    public const int WM_HOTKEY = 0x0312;
    public const int HOTKEY_TOGGLE = 1;   // Ctrl+Alt+N — toggle island
    public const int HOTKEY_EXPAND = 2;   // Ctrl+Alt+Space — expand / collapse
    public const int HOTKEY_HIDE = 3;     // Ctrl+Alt+H — hide completely

    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_ALT = 0x0001;
    public const uint MOD_NOREPEAT = 0x4000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    // QUNS_RUNNING_D3D_FULL_SCREEN = 5. QUNS_BUSY (6) intentionally ignored:
    // it also fires for presentation mode / media playback, which must not hide the island.
    private const int QUNS_RUNNING_D3D_FULL_SCREEN = 5;

    /// <summary>Names of hotkeys that failed to register (e.g. taken by another app), for UI/log.</summary>
    public static IReadOnlyList<string> RegisterGlobalHotKeys(IntPtr hwnd)
    {
        uint modifiers = MOD_CONTROL | MOD_ALT | MOD_NOREPEAT;
        var failed = new List<string>();
        if (!RegisterHotKey(hwnd, HOTKEY_TOGGLE, modifiers, 0x4E)) failed.Add("Ctrl+Alt+N");   // N
        if (!RegisterHotKey(hwnd, HOTKEY_EXPAND, modifiers, 0x20)) failed.Add("Ctrl+Alt+Space"); // Space
        if (!RegisterHotKey(hwnd, HOTKEY_HIDE, modifiers, 0x48)) failed.Add("Ctrl+Alt+H");    // H
        return failed;
    }

    public static void UnregisterGlobalHotKeys(IntPtr hwnd)
    {
        UnregisterHotKey(hwnd, HOTKEY_TOGGLE);
        UnregisterHotKey(hwnd, HOTKEY_EXPAND);
        UnregisterHotKey(hwnd, HOTKEY_HIDE);
    }

    /// <summary>
    /// Makes the island window never steal activation and hide it from Alt+Tab.
    /// Must be called after the HWND exists.
    /// </summary>
    public static void ApplyIslandStyle(Window window)
    {
        var source = PresentationSource.FromVisual(window) as HwndSource;
        IntPtr hwnd = source?.Handle ?? new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        int style = GetWindowLong(hwnd, GWL_EXSTYLE);
        style |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
        SetWindowLong(hwnd, GWL_EXSTYLE, style);
    }

    /// <summary>True while a D3D fullscreen app (game/video) owns the screen.</summary>
    public static bool IsFullscreenAppRunning()
    {
        int state = SHQueryUserNotificationState(out int pquns) == 0 ? pquns : 1;
        return state == QUNS_RUNNING_D3D_FULL_SCREEN;
    }
}

/// <summary>Clipboard sequence number: changes on every clipboard write (cheap unchanged-check).</summary>
internal static class ClipboardSequence
{
    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    public static uint Get() => GetClipboardSequenceNumber();
}

/// <summary>Monitor placement in device-independent pixels, DPI-aware.</summary>
internal static class MonitorPlacement
{
    public sealed record MonitorInfo(int Index, string DeviceName, bool IsPrimary, Rect DipBounds, Rect DipWorkArea);

    /// <summary>
    /// Enumerates monitors via WinForms Screen (physical pixels) and converts each
    /// monitor's rect using THAT monitor's own DPI (GetDpiForMonitor), not the island
    /// window's transform — the window's DPI only becomes correct after it is placed
    /// on the target monitor, and using it early misplaced the island by the wrong ratio.
    /// </summary>
    public static IReadOnlyList<MonitorInfo> GetMonitors(Window reference)
    {
        var screens = System.Windows.Forms.Screen.AllScreens;
        var result = new List<MonitorInfo>(screens.Length);
        for (int i = 0; i < screens.Length; i++)
        {
            var s = screens[i];
            GetDpiForMonitorInfo(s, out double scaleX, out double scaleY);
            result.Add(new MonitorInfo(
                i,
                s.DeviceName,
                s.Primary,
                new Rect(s.Bounds.X / scaleX, s.Bounds.Y / scaleY, s.Bounds.Width / scaleX, s.Bounds.Height / scaleY),
                new Rect(s.WorkingArea.X / scaleX, s.WorkingArea.Y / scaleY, s.WorkingArea.Width / scaleX, s.WorkingArea.Height / scaleY)));
        }

        return result;
    }

    // PLACEMENT-1 probes. Both return an index into the SAME Screen.AllScreens
    // enumeration GetMonitors uses (matched by device name), or null when the
    // probe fails — the Core policy then falls back honestly, never guesses.
    private const uint MonitorDefaultToNearest = 2; // MONITOR_DEFAULTTONEAREST

    /// <summary>Index of the monitor hosting window <paramref name="hwnd"/>.
    /// MONITOR_DEFAULTTONULL (review): an off-screen/disconnected window
    /// yields null instead of a fabricated nearest monitor, so the cursor
    /// signal gets its designed chance in the policy.</summary>
    public static int? IndexForWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return null;
        IntPtr monitor = MonitorFromWindow(hwnd, 0 /* MONITOR_DEFAULTTONULL */);
        return IndexForMonitorHandle(monitor);
    }

    /// <summary>Index of the monitor under the cursor.</summary>
    public static int? IndexForCursor()
    {
        if (!GetCursorPos(out POINT pt)) return null;
        IntPtr monitor = MonitorFromPoint(pt, MonitorDefaultToNearest);
        return IndexForMonitorHandle(monitor);
    }

    // NOTE (live-verified PLACEMENT-1): Screen.FromHandle returned EMPTY
    // DeviceName on this 3-monitor machine while native GetMonitorInfo
    // resolved \\.\DISPLAY2 correctly — so the probe uses the native API:
    // match by device name first, then by exact monitor rect vs AllScreens.
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    private static int? IndexForMonitorHandle(IntPtr monitor)
    {
        if (monitor == IntPtr.Zero) return null;
        try
        {
            var screens = System.Windows.Forms.Screen.AllScreens;
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfoW(monitor, ref info))
            {
                if (!string.IsNullOrWhiteSpace(info.szDevice))
                {
                    for (int i = 0; i < screens.Length; i++)
                    {
                        if (string.Equals(screens[i].DeviceName, info.szDevice, StringComparison.OrdinalIgnoreCase))
                        {
                            return i;
                        }
                    }
                }

                // Rect fallback: probe monitor rect == a Screen's Bounds.
                for (int i = 0; i < screens.Length; i++)
                {
                    var b = screens[i].Bounds;
                    if (b.X == info.rcMonitor.Left && b.Y == info.rcMonitor.Top
                        && b.Width == info.rcMonitor.Right - info.rcMonitor.Left
                        && b.Height == info.rcMonitor.Bottom - info.rcMonitor.Top)
                    {
                        return i;
                    }
                }
            }
        }
        catch
        {
            // Probe failures degrade to null (cursor/manual fallback upstream).
        }

        return null;
    }

    private static void GetDpiForMonitorInfo(System.Windows.Forms.Screen screen, out double scaleX, out double scaleY)
    {
        scaleX = 1.0;
        scaleY = 1.0;
        try
        {
            var probe = new RECT
            {
                Left = screen.Bounds.X,
                Top = screen.Bounds.Y,
                Right = screen.Bounds.X + Math.Max(1, screen.Bounds.Width / 2),
                Bottom = screen.Bounds.Y + Math.Max(1, screen.Bounds.Height / 2),
            };
            var hmonitor = MonitorFromRect(ref probe, 2 /* MONITOR_DEFAULTTONEAREST */);
            if (hmonitor != IntPtr.Zero
                && GetDpiForMonitor(hmonitor, 0 /* MDT_EFFECTIVE_DPI */, out uint dpiX, out uint dpiY) == 0
                && dpiX > 0 && dpiY > 0)
            {
                scaleX = dpiX / 96.0;
                scaleY = dpiY / 96.0;
            }
        }
        catch
        {
            // Fall back to 100% — island still lands on-screen, just possibly offset.
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(ref RECT lprc, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    /// <summary>Horizontal center X for a monitor work area.</summary>
    public static double CenterX(Rect dipWorkArea) => dipWorkArea.X + dipWorkArea.Width / 2;

    /// <summary>Top Y for the island (work-area top + configured offset).</summary>
    public static double TopY(Rect dipWorkArea, double offset) => dipWorkArea.Y + offset;
}
