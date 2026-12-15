using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NexusIsland.Platform;

/// <summary>
/// Foreground-window process name (PER-1) via GetForegroundWindow +
/// GetWindowThreadProcessId. Privacy: only the process name is read — window
/// titles are never queried, shown, or logged. The island's own window is
/// ignored so the label keeps showing the app the user is actually using.
/// </summary>
internal static class ForegroundApp
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    /// <summary>PLACEMENT-1: raw foreground HWND for monitor probing (0 = none).
    /// Handle only — titles remain unqueried per the privacy contract above.</summary>
    public static IntPtr GetForegroundWindowHandle() => GetForegroundWindow();

    /// <summary>Process name of the foreground window, or null when unavailable
    /// (no foreground window, our own island, or the process already exited).</summary>
    public static string? GetCurrentProcessName(int ownProcessId)
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            return null;
        }

        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == (uint)ownProcessId)
        {
            return null;
        }

        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch (Exception)
        {
            return null; // process exited between the query and the open — keep the last label
        }
    }
}
