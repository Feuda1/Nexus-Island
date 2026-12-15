using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class PomodoroDurationsTests
{
    [Theory]
    [InlineData(25, 25, 5, 15)]   // classic preset
    [InlineData(50, 50, 10, 30)]  // classic preset
    [InlineData(15, 15, 3, 9)]
    [InlineData(90, 90, 18, 54)]
    [InlineData(30, 30, 6, 18)]
    [InlineData(10, 10, 2, 6)]
    public void DeriveBreaks_KnownValues(int input, int work, int shortBreak, int longBreak)
    {
        var r = PomodoroDurations.DeriveBreaks(input);
        Assert.Equal((work, shortBreak, longBreak), r);
    }

    [Fact]
    public void DeriveBreaks_OneMinute_ShortBreakClampedToOne()
    {
        // work/5 = 0.2 -> rounds to 0 -> clamped to legal minimum 1.
        var r = PomodoroDurations.DeriveBreaks(1);
        Assert.Equal((1, 1, 1), r);
    }

    [Fact]
    public void DeriveBreaks_HalfRoundsAwayFromZero()
    {
        // 27/5 = 5.4 -> 5; 27*3/5 = 16.2 -> 16.
        Assert.Equal((27, 5, 16), PomodoroDurations.DeriveBreaks(27));
        // 28/5 = 5.6 -> 6; 28*3/5 = 16.8 -> 17.
        Assert.Equal((28, 6, 17), PomodoroDurations.DeriveBreaks(28));
        // 23/5 = 4.6 -> 5; 23*3/5 = 13.8 -> 14.
        Assert.Equal((23, 5, 14), PomodoroDurations.DeriveBreaks(23));
    }

    [Fact]
    public void DeriveBreaks_ExactDivisions_AndSmallClamps()
    {
        // Integer work can never land on a .5 midpoint (fractions are .0/.2/.4/.6/.8),
        // so AwayFromZero vs banker's rounding is indistinguishable here; the
        // .4/.6 ordinary-rounding cases live in DeriveBreaks_HalfRoundsAwayFromZero.
        // Exact divisions: 35/5=7, 35*3/5=21.
        Assert.Equal((35, 7, 21), PomodoroDurations.DeriveBreaks(35));
        // work=2: short 0.4->0->clamp 1; long 1.2->1.
        Assert.Equal((2, 1, 1), PomodoroDurations.DeriveBreaks(2));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-10)]
    [InlineData(int.MinValue)]
    public void DeriveBreaks_NonPositive_FallsBackToClassic25(int workMinutes)
    {
        Assert.Equal((25, 5, 15), PomodoroDurations.DeriveBreaks(workMinutes));
    }

    [Fact]
    public void DeriveBreaks_AboveMax_ClampedTo240()
    {
        var r = PomodoroDurations.DeriveBreaks(241);
        Assert.Equal((240, 48, 144), r);
        Assert.Equal(r, PomodoroDurations.DeriveBreaks(int.MaxValue));
    }

    [Fact]
    public void DeriveBreaks_AtMax_LegalForSettingsClamp()
    {
        var r = PomodoroDurations.DeriveBreaks(240);
        Assert.Equal((240, 48, 144), r);
        // Every component fits IslandSettings' 1..240 clamp.
        Assert.InRange(r.Work, 1, 240);
        Assert.InRange(r.ShortBreak, 1, 240);
        Assert.InRange(r.LongBreak, 1, 240);
    }

    [Fact]
    public void DeriveBreaks_AlwaysLegal_ForAnyInt()
    {
        foreach (int input in new[] { int.MinValue, -1, 0, 1, 5, 47, 240, 241, int.MaxValue })
        {
            var r = PomodoroDurations.DeriveBreaks(input);
            Assert.InRange(r.Work, PomodoroDurations.MinWorkMinutes, PomodoroDurations.MaxWorkMinutes);
            Assert.InRange(r.ShortBreak, 1, 240);
            Assert.InRange(r.LongBreak, 1, 240);
            // Short break never exceeds long break for legal work lengths.
            Assert.True(r.ShortBreak <= r.LongBreak, $"input={input}: short {r.ShortBreak} > long {r.LongBreak}");
        }
    }

    [Fact]
    public void DeriveBreaks_ResultAcceptedByTimer()
    {
        var (work, shortBreak, longBreak) = PomodoroDurations.DeriveBreaks(40);
        var timer = new PomodoroTimer(
            TimeSpan.FromMinutes(work),
            TimeSpan.FromMinutes(shortBreak),
            TimeSpan.FromMinutes(longBreak));
        Assert.Equal(TimeSpan.FromMinutes(40), timer.WorkDuration);
        Assert.Equal(TimeSpan.FromMinutes(8), timer.ShortBreakDuration);
        Assert.Equal(TimeSpan.FromMinutes(24), timer.LongBreakDuration);
    }
}
