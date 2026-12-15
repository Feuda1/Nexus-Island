namespace Nexus.Core;

/// <summary>
/// PLACEMENT-1: pure choice of the island's effective monitor index.
/// The shell probes two live signals per tick (foreground window's monitor,
/// cursor's monitor); this policy decides how they combine with the manual
/// setting so the rule stays unit-testable without Win32.
/// </summary>
public static class ActiveMonitorPolicy
{
    /// <summary>
    /// Effective index into a monitor list of <paramref name="monitorCount"/>:
    /// follow off → clamped manual index; follow on → foreground monitor if
    /// known, else cursor monitor, else manual. Unknown/out-of-range signals
    /// degrade to the clamped manual index — never an exception, never a
    /// fabricated monitor. Index spaces must match the shell's enumeration
    /// (WinForms Screen.AllScreens order); the shell maps its probes into it.
    /// </summary>
    public static int Pick(
        int monitorCount,
        int manualIndex,
        int? foregroundIndex,
        int? cursorIndex,
        bool followActiveMonitor)
    {
        if (monitorCount <= 0)
        {
            return 0;
        }

        int manual = Math.Clamp(manualIndex, 0, monitorCount - 1);
        if (!followActiveMonitor)
        {
            return manual;
        }

        if (foregroundIndex is { } fg && fg >= 0 && fg < monitorCount)
        {
            return fg;
        }

        if (cursorIndex is { } cur && cur >= 0 && cur < monitorCount)
        {
            return cur;
        }

        return manual;
    }
}
