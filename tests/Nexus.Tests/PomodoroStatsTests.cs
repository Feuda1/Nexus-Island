using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class PomodoroStatsTests
{
    [Fact]
    public void FreshStats_EmptySummaryLine()
    {
        var stats = new PomodoroStats();
        Assert.Equal(0, stats.TotalWorkSessions);
        Assert.Equal(0, stats.TotalFocusMinutes);
        Assert.Equal(string.Empty, stats.FormatSummaryLine());
    }

    [Fact]
    public void RecordCompletedWorkSession_CountsSessionAndRoundedMinutes()
    {
        var stats = new PomodoroStats();
        stats.RecordCompletedWorkSession(TimeSpan.FromMinutes(25));
        stats.RecordCompletedWorkSession(TimeSpan.FromMinutes(49.6)); // rounds to 50
        stats.RecordCompletedWorkSession(TimeSpan.FromMinutes(25));

        Assert.Equal(3, stats.TotalWorkSessions);
        Assert.Equal(100, stats.TotalFocusMinutes);
        Assert.Equal("Всего: 3 сессии · 100 мин фокуса", stats.FormatSummaryLine());
    }

    [Theory]
    [InlineData(1, "Всего: 1 сессия · 25 мин фокуса")]
    [InlineData(2, "Всего: 2 сессии · 50 мин фокуса")]
    [InlineData(5, "Всего: 5 сессий · 125 мин фокуса")]
    [InlineData(11, "Всего: 11 сессий · 275 мин фокуса")]
    [InlineData(21, "Всего: 21 сессия · 525 мин фокуса")]
    [InlineData(22, "Всего: 22 сессии · 550 мин фокуса")]
    [InlineData(25, "Всего: 25 сессий · 625 мин фокуса")]
    public void FormatSummaryLine_PluralForms(int sessions, string expected)
    {
        var stats = new PomodoroStats(sessions, sessions * 25);
        Assert.Equal(expected, stats.FormatSummaryLine());
    }

    [Fact]
    public void FormatSummaryLine_ThousandPlusMinutes_ShowsHours()
    {
        var stats = new PomodoroStats(50, 1250);
        Assert.Equal("Всего: 50 сессий · 20 ч фокуса", stats.FormatSummaryLine());

        var boundary = new PomodoroStats(40, 1000);
        Assert.Equal("Всего: 40 сессий · 16 ч фокуса", boundary.FormatSummaryLine());

        var justBelow = new PomodoroStats(39, 999);
        Assert.Equal("Всего: 39 сессий · 999 мин фокуса", justBelow.FormatSummaryLine());
    }

    [Theory]
    [InlineData(111, "Всего: 111 сессий · 111 мин фокуса")]
    [InlineData(112, "Всего: 112 сессий · 112 мин фокуса")]
    [InlineData(114, "Всего: 114 сессий · 114 мин фокуса")]
    [InlineData(121, "Всего: 121 сессия · 121 мин фокуса")]
    public void FormatSummaryLine_teenExceptionZone(int sessions, string expected)
    {
        var stats = new PomodoroStats(sessions, sessions);
        Assert.Equal(expected, stats.FormatSummaryLine());
    }

    [Fact]
    public void Constructor_ClampsOutOfRangeCounters()
    {
        var stats = new PomodoroStats(-5, -1);
        Assert.Equal(0, stats.TotalWorkSessions);
        Assert.Equal(0, stats.TotalFocusMinutes);

        var huge = new PomodoroStats(int.MaxValue, int.MaxValue);
        Assert.Equal(PomodoroStats.MaxSessions, huge.TotalWorkSessions);
        Assert.Equal(PomodoroStats.MaxFocusMinutes, huge.TotalFocusMinutes);
    }

    [Fact]
    public void RecordCompletedWorkSession_SaturatesAtCaps()
    {
        var stats = new PomodoroStats(PomodoroStats.MaxSessions, PomodoroStats.MaxFocusMinutes);
        stats.RecordCompletedWorkSession(TimeSpan.FromMinutes(25));

        Assert.Equal(PomodoroStats.MaxSessions, stats.TotalWorkSessions);
        Assert.Equal(PomodoroStats.MaxFocusMinutes, stats.TotalFocusMinutes);
    }

    [Fact]
    public void RecordCompletedWorkSession_HugeDuration_SaturatesInsteadOfOverflowing()
    {
        var stats = new PomodoroStats(1, 25);
        stats.RecordCompletedWorkSession(TimeSpan.MaxValue);

        Assert.Equal(2, stats.TotalWorkSessions);
        Assert.Equal(PomodoroStats.MaxFocusMinutes, stats.TotalFocusMinutes);
    }

    [Fact]
    public void RecordCompletedWorkSession_NegativeDuration_NeverSubtracts()
    {
        var stats = new PomodoroStats(2, 50);
        stats.RecordCompletedWorkSession(TimeSpan.FromMinutes(-25));

        Assert.Equal(3, stats.TotalWorkSessions); // session counted
        Assert.Equal(50, stats.TotalFocusMinutes); // minutes floored at 0 added
    }
}
