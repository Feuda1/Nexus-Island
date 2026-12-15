namespace Nexus.Core;

/// <summary>Phase of a Pomodoro cycle (WRK-1).</summary>
public enum PomodoroPhase
{
    Work,
    ShortBreak,
    LongBreak,
}

/// <summary>
/// Pure Pomodoro timer state machine (WRK-1): no threads or clocks inside —
/// the shell drives it by calling <see cref="Tick"/> with elapsed time.
/// Crossing a phase boundary discards any overshoot: the next phase always
/// starts at its full duration.
/// </summary>
public sealed class PomodoroTimer
{
    /// <summary>Default work duration used by the parameterless constructor.</summary>
    public static readonly TimeSpan DefaultWork = TimeSpan.FromMinutes(25);

    /// <summary>Default short-break duration used by the parameterless constructor.</summary>
    public static readonly TimeSpan DefaultShortBreak = TimeSpan.FromMinutes(5);

    /// <summary>Default long-break duration used by the parameterless constructor.</summary>
    public static readonly TimeSpan DefaultLongBreak = TimeSpan.FromMinutes(15);

    public PomodoroTimer(
        TimeSpan? work = null,
        TimeSpan? shortBreak = null,
        TimeSpan? longBreak = null,
        int cyclesBeforeLongBreak = 4)
    {
        WorkDuration = ValidateDuration(work ?? DefaultWork, nameof(work));
        ShortBreakDuration = ValidateDuration(shortBreak ?? DefaultShortBreak, nameof(shortBreak));
        LongBreakDuration = ValidateDuration(longBreak ?? DefaultLongBreak, nameof(longBreak));
        if (cyclesBeforeLongBreak < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(cyclesBeforeLongBreak),
                cyclesBeforeLongBreak,
                "Cycles before a long break must be at least 1.");
        }

        CyclesBeforeLongBreak = cyclesBeforeLongBreak;
        Phase = PomodoroPhase.Work;
        Remaining = WorkDuration;
    }

    public PomodoroPhase Phase { get; private set; }

    public TimeSpan Remaining { get; private set; }

    public bool IsRunning { get; private set; }

    public int CompletedWorkSessions { get; private set; }

    public int CyclesBeforeLongBreak { get; }

    public TimeSpan WorkDuration { get; }

    public TimeSpan ShortBreakDuration { get; }

    public TimeSpan LongBreakDuration { get; }

    /// <summary>Fraction of the current phase already elapsed, 0..1.</summary>
    public double PhaseProgress
    {
        get
        {
            double total = DurationFor(Phase).TotalSeconds;
            if (total <= 0)
            {
                return 1.0;
            }

            double progress = 1.0 - Remaining.TotalSeconds / total;
            return Math.Clamp(progress, 0.0, 1.0);
        }
    }

    /// <summary>Raised with the phase that just finished when <see cref="Tick"/> crosses a boundary.</summary>
    public event Action<PomodoroPhase>? PhaseCompleted;

    /// <summary>Starts (or resumes) the timer; no-op if already running.</summary>
    public void Start() => IsRunning = true;

    /// <summary>Pauses the timer; the remaining time is kept.</summary>
    public void Pause() => IsRunning = false;

    /// <summary>Back to a fresh work phase, paused, with no completed sessions.</summary>
    public void Reset()
    {
        Phase = PomodoroPhase.Work;
        Remaining = WorkDuration;
        CompletedWorkSessions = 0;
        IsRunning = false;
    }

    /// <summary>
    /// Advances the timer by <paramref name="elapsed"/>. Returns true when a
    /// phase boundary was crossed; any overshoot past zero is discarded and
    /// the next phase starts at its full duration.
    /// </summary>
    public bool Tick(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(elapsed), elapsed, "Elapsed time must not be negative.");
        }

        if (!IsRunning || elapsed == TimeSpan.Zero)
        {
            return false;
        }

        Remaining -= elapsed;
        if (Remaining > TimeSpan.Zero)
        {
            return false;
        }

        PomodoroPhase finished = Phase;
        Advance(countWorkCompletion: true);
        PhaseCompleted?.Invoke(finished);
        return true;
    }

    /// <summary>
    /// Jumps to the next phase immediately. A skipped work session does not
    /// count as completed and <see cref="PhaseCompleted"/> is not raised;
    /// the running state is preserved. The long-break cadence counts completed
    /// sessions only, so skipping the Nth work phase delays the long break
    /// until the Nth session is actually completed.
    /// </summary>
    public void Skip() => Advance(countWorkCompletion: false);

    private void Advance(bool countWorkCompletion)
    {
        switch (Phase)
        {
            case PomodoroPhase.Work:
                if (countWorkCompletion)
                {
                    CompletedWorkSessions++;
                    Phase = CompletedWorkSessions % CyclesBeforeLongBreak == 0
                        ? PomodoroPhase.LongBreak
                        : PomodoroPhase.ShortBreak;
                }
                else
                {
                    Phase = PomodoroPhase.ShortBreak;
                }

                break;
            default: // ShortBreak / LongBreak
                Phase = PomodoroPhase.Work;
                break;
        }

        Remaining = DurationFor(Phase);
    }

    private TimeSpan DurationFor(PomodoroPhase phase) => phase switch
    {
        PomodoroPhase.Work => WorkDuration,
        PomodoroPhase.LongBreak => LongBreakDuration,
        _ => ShortBreakDuration,
    };

    private static TimeSpan ValidateDuration(TimeSpan value, string paramName)
    {
        if (value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "Duration must be positive.");
        }

        return value;
    }
}

/// <summary>
/// Derives break durations for a custom work length (WRK-4): short break is
/// work/5 rounded half away from zero, clamped to the timer's legal 1..240
/// minute settings range; long break is work*3/5 on the same rounding and
/// clamp. Work itself is clamped to 1..240 — unusable input (non-positive)
/// falls back to the classic 25-minute work duration, never throws.
/// </summary>
public static class PomodoroDurations
{
    public const int MinWorkMinutes = 1;
    public const int MaxWorkMinutes = 240;

    public static (int Work, int ShortBreak, int LongBreak) DeriveBreaks(int workMinutes)
    {
        int work = workMinutes < MinWorkMinutes
            ? (int)PomodoroTimer.DefaultWork.TotalMinutes
            : Math.Min(workMinutes, MaxWorkMinutes);
        int shortBreak = ClampBreak(Math.Round(work / 5.0, MidpointRounding.AwayFromZero));
        int longBreak = ClampBreak(Math.Round(work * 3.0 / 5.0, MidpointRounding.AwayFromZero));
        return (work, shortBreak, longBreak);
    }

    private static int ClampBreak(double minutes) =>
        (int)Math.Clamp(Math.Round(minutes, MidpointRounding.AwayFromZero), MinWorkMinutes, MaxWorkMinutes);
}
