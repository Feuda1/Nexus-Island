using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class PomodoroTests
{
    private static PomodoroTimer Started()
    {
        PomodoroTimer timer = new();
        timer.Start();
        return timer;
    }

    // --- Defaults & constructor ---

    [Fact]
    public void Defaults_AreWorkPhaseFullRemainingPausedZeroProgress()
    {
        PomodoroTimer timer = new();

        Assert.Equal(PomodoroPhase.Work, timer.Phase);
        Assert.Equal(TimeSpan.FromMinutes(25), timer.Remaining);
        Assert.False(timer.IsRunning);
        Assert.Equal(0, timer.CompletedWorkSessions);
        Assert.Equal(0.0, timer.PhaseProgress, precision: 10);
        Assert.Equal(4, timer.CyclesBeforeLongBreak);
        Assert.Equal(TimeSpan.FromMinutes(25), timer.WorkDuration);
        Assert.Equal(TimeSpan.FromMinutes(5), timer.ShortBreakDuration);
        Assert.Equal(TimeSpan.FromMinutes(15), timer.LongBreakDuration);
        Assert.Equal(TimeSpan.FromMinutes(25), PomodoroTimer.DefaultWork);
        Assert.Equal(TimeSpan.FromMinutes(5), PomodoroTimer.DefaultShortBreak);
        Assert.Equal(TimeSpan.FromMinutes(15), PomodoroTimer.DefaultLongBreak);
    }

    [Fact]
    public void Ctor_CustomDurations_Respected()
    {
        PomodoroTimer timer = new(
            work: TimeSpan.FromMinutes(50),
            shortBreak: TimeSpan.FromMinutes(10),
            longBreak: TimeSpan.FromMinutes(30),
            cyclesBeforeLongBreak: 2);

        Assert.Equal(TimeSpan.FromMinutes(50), timer.WorkDuration);
        Assert.Equal(TimeSpan.FromMinutes(10), timer.ShortBreakDuration);
        Assert.Equal(TimeSpan.FromMinutes(30), timer.LongBreakDuration);
        Assert.Equal(2, timer.CyclesBeforeLongBreak);
        Assert.Equal(TimeSpan.FromMinutes(50), timer.Remaining);
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(-1)]
    [InlineData(0)]
    public void Ctor_NonPositiveDurations_Throw(int minutes)
    {
        TimeSpan value = TimeSpan.FromMinutes(minutes);
        Assert.Throws<ArgumentOutOfRangeException>(() => new PomodoroTimer(work: value));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PomodoroTimer(shortBreak: value));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PomodoroTimer(longBreak: value));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Ctor_CyclesBelowOne_Throws(int cycles)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PomodoroTimer(cyclesBeforeLongBreak: cycles));
    }

    // --- Start / Pause / Tick guards ---

    [Fact]
    public void StartPause_ToggleRunningFlag()
    {
        PomodoroTimer timer = new();

        timer.Start();
        Assert.True(timer.IsRunning);

        timer.Start(); // no-op while running
        Assert.True(timer.IsRunning);

        timer.Pause();
        Assert.False(timer.IsRunning);

        timer.Pause(); // no-op while paused
        Assert.False(timer.IsRunning);
    }

    [Fact]
    public void Tick_WhilePaused_IsNoOp()
    {
        PomodoroTimer timer = new();

        bool crossed = timer.Tick(TimeSpan.FromMinutes(10));

        Assert.False(crossed);
        Assert.Equal(TimeSpan.FromMinutes(25), timer.Remaining);
        Assert.Equal(PomodoroPhase.Work, timer.Phase);
    }

    [Fact]
    public void Tick_Zero_IsNoOp()
    {
        PomodoroTimer timer = Started();

        bool crossed = timer.Tick(TimeSpan.Zero);

        Assert.False(crossed);
        Assert.Equal(TimeSpan.FromMinutes(25), timer.Remaining);
    }

    [Fact]
    public void Tick_Negative_Throws()
    {
        PomodoroTimer timer = Started();

        Assert.Throws<ArgumentOutOfRangeException>(() => timer.Tick(TimeSpan.FromSeconds(-1)));
    }

    // --- Partial progress ---

    [Fact]
    public void Tick_Partial_ReducesRemainingAndProgress()
    {
        PomodoroTimer timer = Started();

        bool crossed = timer.Tick(TimeSpan.FromMinutes(12.5));

        Assert.False(crossed);
        Assert.Equal(TimeSpan.FromMinutes(12.5), timer.Remaining);
        Assert.Equal(0.5, timer.PhaseProgress, precision: 10);
        Assert.Equal(PomodoroPhase.Work, timer.Phase);
    }

    [Fact]
    public void PhaseProgress_JustBeforeBoundary_IsBelowOne()
    {
        PomodoroTimer timer = Started();

        timer.Tick(TimeSpan.FromMinutes(25) - TimeSpan.FromSeconds(1));

        Assert.True(timer.PhaseProgress < 1.0);
        Assert.True(timer.PhaseProgress > 0.99);
        Assert.Equal(PomodoroPhase.Work, timer.Phase);
    }

    [Fact]
    public void PhaseProgress_AfterBoundaryCompletion_StaysWithinRange()
    {
        PomodoroTimer timer = Started();

        timer.Tick(TimeSpan.FromMinutes(25));

        // Fresh break: full remaining, no progress yet (not stuck at 1).
        Assert.InRange(timer.PhaseProgress, 0.0, 1.0);
        Assert.Equal(0.0, timer.PhaseProgress, precision: 10);
    }

    // --- Phase completion via Tick ---

    [Fact]
    public void Tick_ExactlyRemaining_CompletesWorkToShortBreak()
    {
        PomodoroTimer timer = Started();
        List<PomodoroPhase> events = new();
        timer.PhaseCompleted += events.Add;

        bool crossed = timer.Tick(TimeSpan.FromMinutes(25));

        Assert.True(crossed);
        Assert.Equal(PomodoroPhase.ShortBreak, timer.Phase);
        Assert.Equal(TimeSpan.FromMinutes(5), timer.Remaining);
        Assert.Equal(1, timer.CompletedWorkSessions);
        Assert.True(timer.IsRunning);
        Assert.Single(events);
        Assert.Equal(PomodoroPhase.Work, events[0]);
    }

    [Fact]
    public void Tick_Overshoot_DiscardsExcessAndStartsNextPhaseFull()
    {
        PomodoroTimer timer = Started();

        bool crossed = timer.Tick(TimeSpan.FromMinutes(30));

        Assert.True(crossed);
        Assert.Equal(PomodoroPhase.ShortBreak, timer.Phase);
        Assert.Equal(TimeSpan.FromMinutes(5), timer.Remaining);
        Assert.Equal(1, timer.CompletedWorkSessions);
    }

    [Fact]
    public void Tick_FourthWorkCompletion_GoesToLongBreak()
    {
        PomodoroTimer timer = Started();

        // Sessions 1-3: work -> short break -> work.
        for (int i = 0; i < 3; i++)
        {
            Assert.True(timer.Tick(TimeSpan.FromMinutes(25)));
            Assert.Equal(PomodoroPhase.ShortBreak, timer.Phase);
            Assert.True(timer.Tick(TimeSpan.FromMinutes(5)));
            Assert.Equal(PomodoroPhase.Work, timer.Phase);
        }

        Assert.True(timer.Tick(TimeSpan.FromMinutes(25)));

        Assert.Equal(PomodoroPhase.LongBreak, timer.Phase);
        Assert.Equal(TimeSpan.FromMinutes(15), timer.Remaining);
        Assert.Equal(4, timer.CompletedWorkSessions);
    }

    [Fact]
    public void Tick_BreakCompletion_ReturnsToWorkWithoutCountingSession()
    {
        PomodoroTimer timer = Started();
        List<PomodoroPhase> events = new();
        timer.PhaseCompleted += events.Add;
        timer.Tick(TimeSpan.FromMinutes(25));

        bool crossed = timer.Tick(TimeSpan.FromMinutes(5));

        Assert.True(crossed);
        Assert.Equal(PomodoroPhase.Work, timer.Phase);
        Assert.Equal(TimeSpan.FromMinutes(25), timer.Remaining);
        Assert.Equal(1, timer.CompletedWorkSessions);
        Assert.Equal(new[] { PomodoroPhase.Work, PomodoroPhase.ShortBreak }, events);
    }

    [Fact]
    public void Tick_LongBreakCompletion_ReturnsToWork()
    {
        PomodoroTimer timer = new(cyclesBeforeLongBreak: 1);
        timer.Start();
        timer.Tick(TimeSpan.FromMinutes(25));
        Assert.Equal(PomodoroPhase.LongBreak, timer.Phase);

        Assert.True(timer.Tick(TimeSpan.FromMinutes(15)));

        Assert.Equal(PomodoroPhase.Work, timer.Phase);
        Assert.Equal(TimeSpan.FromMinutes(25), timer.Remaining);
        Assert.Equal(1, timer.CompletedWorkSessions);
    }

    // --- Reset ---

    [Fact]
    public void Reset_RestoresInitialState()
    {
        PomodoroTimer timer = Started();
        timer.Tick(TimeSpan.FromMinutes(25)); // -> ShortBreak, Completed=1
        timer.Tick(TimeSpan.FromMinutes(1));

        timer.Reset();

        Assert.Equal(PomodoroPhase.Work, timer.Phase);
        Assert.Equal(TimeSpan.FromMinutes(25), timer.Remaining);
        Assert.Equal(0, timer.CompletedWorkSessions);
        Assert.False(timer.IsRunning);
        Assert.Equal(0.0, timer.PhaseProgress, precision: 10);
    }

    // --- Skip ---

    [Fact]
    public void Skip_FromWork_GoesToShortBreakWithoutCountingOrEvent()
    {
        PomodoroTimer timer = Started();
        List<PomodoroPhase> events = new();
        timer.PhaseCompleted += events.Add;

        timer.Skip();

        Assert.Equal(PomodoroPhase.ShortBreak, timer.Phase);
        Assert.Equal(TimeSpan.FromMinutes(5), timer.Remaining);
        Assert.Equal(0, timer.CompletedWorkSessions);
        Assert.Empty(events);
    }

    [Fact]
    public void Skip_FromBreak_GoesToWork()
    {
        PomodoroTimer timer = Started();
        timer.Skip(); // Work -> ShortBreak

        timer.Skip(); // ShortBreak -> Work

        Assert.Equal(PomodoroPhase.Work, timer.Phase);
        Assert.Equal(TimeSpan.FromMinutes(25), timer.Remaining);
        Assert.Equal(0, timer.CompletedWorkSessions);
    }

    [Fact]
    public void Skip_FromLongBreak_GoesToWork()
    {
        PomodoroTimer timer = new(cyclesBeforeLongBreak: 1);
        timer.Start();
        timer.Tick(TimeSpan.FromMinutes(25)); // -> LongBreak, Completed=1

        timer.Skip();

        Assert.Equal(PomodoroPhase.Work, timer.Phase);
        Assert.Equal(1, timer.CompletedWorkSessions);
    }

    [Fact]
    public void Skip_AtLongBreakBoundary_LongBreakCountsCompletedSessionsOnly()
    {
        // Cadence decision (pinned): the long break follows every 4th COMPLETED
        // work session; a skipped session does not advance the cadence.
        PomodoroTimer timer = Started();

        for (int i = 0; i < 3; i++)
        {
            Assert.True(timer.Tick(TimeSpan.FromMinutes(25))); // -> ShortBreak, Completed++
            Assert.True(timer.Tick(TimeSpan.FromMinutes(5)));  // -> Work
        }

        Assert.Equal(3, timer.CompletedWorkSessions);

        timer.Skip(); // 4th started session skipped: no count, short break

        Assert.Equal(PomodoroPhase.ShortBreak, timer.Phase);
        Assert.Equal(3, timer.CompletedWorkSessions);

        Assert.True(timer.Tick(TimeSpan.FromMinutes(5))); // -> Work
        Assert.True(timer.Tick(TimeSpan.FromMinutes(25))); // 4th completed -> LongBreak

        Assert.Equal(PomodoroPhase.LongBreak, timer.Phase);
        Assert.Equal(TimeSpan.FromMinutes(15), timer.Remaining);
        Assert.Equal(4, timer.CompletedWorkSessions);
    }

    [Fact]
    public void Skip_PreservesRunningState()
    {
        PomodoroTimer running = Started();
        running.Skip();
        Assert.True(running.IsRunning);

        PomodoroTimer paused = new();
        paused.Skip();
        Assert.False(paused.IsRunning);
        Assert.Equal(PomodoroPhase.ShortBreak, paused.Phase);
    }
}
