namespace Nexus.Core;

/// <summary>
/// Time-of-day window logic for scheduled Do-Not-Disturb (AUTO-1), expressed
/// in minutes of day (0..1439). The start minute is inclusive, the end minute
/// exclusive; a window whose end is not after its start wraps past midnight
/// (e. 22:00-08:00). A zero-length window (start == end) is never active.
/// </summary>
public static class DndSchedule
{
    public const int MinutesPerDay = 24 * 60;

    /// <summary>Night window 22:00-08:00 used as the default preset.</summary>
    public const int DefaultStartMinutes = 22 * 60;

    /// <summary>Night window 22:00-08:00 used as the default preset.</summary>
    public const int DefaultEndMinutes = 8 * 60;

    /// <summary>
    /// Whether <paramref name="minuteOfDay"/> falls inside the [start, end)
    /// window, wrapping past midnight when end &lt; start. Arguments are
    /// normalized modulo a day, so out-of-range values wrap instead of throwing.
    /// </summary>
    public static bool IsActive(int minuteOfDay, int startMinute, int endMinute)
    {
        int minute = Normalize(minuteOfDay);
        int start = Normalize(startMinute);
        int end = Normalize(endMinute);
        if (start == end)
        {
            return false;
        }

        return start < end
            ? minute >= start && minute < end
            : minute >= start || minute < end;
    }

    /// <summary>Formats minutes-of-day as "HH:MM" (normalized first).</summary>
    public static string Format(int minuteOfDay)
    {
        int minute = Normalize(minuteOfDay);
        return $"{minute / 60:D2}:{minute % 60:D2}";
    }

    private static int Normalize(int minuteOfDay) =>
        ((minuteOfDay % MinutesPerDay) + MinutesPerDay) % MinutesPerDay;
}
