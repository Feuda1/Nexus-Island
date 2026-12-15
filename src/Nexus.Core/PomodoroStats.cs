namespace Nexus.Core;

/// <summary>
/// Lifetime pomodoro totals persisted in settings (WRK-3): completed work
/// sessions and the focus minutes they represent. Unlike the per-process
/// <see cref="PomodoroTimer.CompletedWorkSessions"/> counter (reset on
/// restart), these survive restarts so the Focus page can show an honest
/// all-time summary. A session counts only when its work phase completes
/// naturally — <see cref="PomodoroTimer.Skip"/> never reaches the shell's
/// completion handler, so skipped work is never recorded.
/// </summary>
public sealed class PomodoroStats
{
    /// <summary>Upper sanity bound for persisted counters; anything above
    /// (corrupt or hand-edited settings) sanitizes back to this cap.</summary>
    public const int MaxSessions = 1_000_000;

    public const int MaxFocusMinutes = 100_000_000;

    public int TotalWorkSessions { get; private set; }

    public int TotalFocusMinutes { get; private set; }

    public PomodoroStats(int totalWorkSessions = 0, int totalFocusMinutes = 0)
    {
        TotalWorkSessions = ClampSessions(totalWorkSessions);
        TotalFocusMinutes = ClampMinutes(totalFocusMinutes);
    }

    public static int ClampSessions(int value) => Math.Clamp(value, 0, MaxSessions);

    public static int ClampMinutes(int value) => Math.Clamp(value, 0, MaxFocusMinutes);

    /// <summary>Records one naturally completed work session of the given
    /// duration (the preset in effect when it finished). Counters saturate
    /// at their caps instead of overflowing.</summary>
    public void RecordCompletedWorkSession(TimeSpan workDuration)
    {
        TotalWorkSessions = ClampSessions(TotalWorkSessions + 1);
        long minutes = Math.Max(0, (long)Math.Round(workDuration.TotalMinutes));
        // Cap the added amount before adding so the int sum stays far from
        // overflow (total <= cap + MaxFocusMinutes) and truly saturates.
        long added = Math.Min(minutes, MaxFocusMinutes);
        TotalFocusMinutes = ClampMinutes(TotalFocusMinutes + (int)added);
    }

    /// <summary>All-time summary line for the Focus page: empty until the
    /// first session is recorded (the line stays hidden rather than
    /// showing a hollow "0"). Sessions use Russian plurals; minutes are
    /// shown as whole hours (truncated) once past a thousand ("20 ч").</summary>
    public string FormatSummaryLine()
    {
        if (TotalWorkSessions <= 0)
        {
            return string.Empty;
        }

        return TotalFocusMinutes < 1000
            ? $"Всего: {TotalWorkSessions} {Plural(TotalWorkSessions, "сессия", "сессии", "сессий")} · {TotalFocusMinutes} мин фокуса"
            : $"Всего: {TotalWorkSessions} {Plural(TotalWorkSessions, "сессия", "сессии", "сессий")} · {TotalFocusMinutes / 60} ч фокуса";
    }

    private static string Plural(long n, string one, string few, string many)
    {
        long mod10 = n % 10;
        long mod100 = n % 100;
        if (mod10 == 1 && mod100 != 11)
        {
            return one;
        }

        if (mod10 is >= 2 and <= 4 && mod100 is not (>= 12 and <= 14))
        {
            return few;
        }

        return many;
    }
}
