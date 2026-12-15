using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class RelativeTimeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 14, 30, 0, TimeSpan.FromHours(3));

    [Fact]
    public void UnderOneMinute_IsNow()
    {
        Assert.Equal("сейчас", RelativeTime.Format(Now, Now));
        Assert.Equal("сейчас", RelativeTime.Format(Now.AddSeconds(-45), Now));
    }

    [Fact]
    public void FutureTimestamp_ClampsToNow()
    {
        Assert.Equal("сейчас", RelativeTime.Format(Now.AddMinutes(5), Now));
    }

    [Theory]
    [InlineData(1, "1 минуту назад")]
    [InlineData(2, "2 минуты назад")]
    [InlineData(5, "5 минут назад")]
    [InlineData(21, "21 минуту назад")]
    [InlineData(59, "59 минут назад")]
    public void MinutesAgo_UsesPluralForms(int minutes, string expected)
    {
        Assert.Equal(expected, RelativeTime.Format(Now.AddMinutes(-minutes), Now));
    }

    [Theory]
    [InlineData(1, "1 час назад")]
    [InlineData(3, "3 часа назад")]
    [InlineData(12, "12 часов назад")]
    [InlineData(13, "13 часов назад")]
    public void HoursAgoSameDay_UsesPluralForms(int hours, string expected)
    {
        Assert.Equal(expected, RelativeTime.Format(Now.AddHours(-hours), Now));
    }

    [Fact]
    public void Yesterday_SpecificTime_DifferentDay()
    {
        var yesterday = new DateTimeOffset(2026, 12, 14, 23, 45, 0, TimeSpan.FromHours(3));
        Assert.Equal("вчера 23:45", RelativeTime.Format(yesterday, Now));
    }

    [Fact]
    public void OlderThanYesterday_AbsoluteDate()
    {
        var older = new DateTimeOffset(2026, 12, 10, 8, 5, 0, TimeSpan.FromHours(3));
        Assert.Equal("10.12 08:05", RelativeTime.Format(older, Now));
    }

    [Fact]
    public void ExactBoundaries_MinuteAndHour()
    {
        Assert.Equal("1 минуту назад", RelativeTime.Format(Now.AddSeconds(-60), Now));
        Assert.Equal("1 час назад", RelativeTime.Format(Now.AddHours(-1), Now));
    }

    [Fact]
    public void NinetySecondsAcrossMidnight_IsMinutesAgo()
    {
        var now = new DateTimeOffset(2026, 12, 15, 0, 0, 30, TimeSpan.FromHours(3));
        var before = new DateTimeOffset(2026, 12, 14, 23, 59, 0, TimeSpan.FromHours(3));
        Assert.Equal("1 минуту назад", RelativeTime.Format(before, now));
    }

    [Fact]
    public void TwoDaysAgo_EarlyMorning_IsAbsolute()
    {
        var now = new DateTimeOffset(2026, 12, 17, 1, 0, 0, TimeSpan.FromHours(3));
        var twoDaysAgo = new DateTimeOffset(2026, 12, 15, 0, 30, 0, TimeSpan.FromHours(3));
        Assert.Equal("15.12 00:30", RelativeTime.Format(twoDaysAgo, now));
    }

    [Fact]
    public void HoursAgoAcrossMidnight_IsYesterdayNotHours()
    {
        var justAfterMidnight = new DateTimeOffset(2026, 12, 15, 0, 20, 0, TimeSpan.FromHours(3));
        var lateEvening = new DateTimeOffset(2026, 12, 14, 22, 10, 0, TimeSpan.FromHours(3));
        Assert.Equal("вчера 22:10", RelativeTime.Format(lateEvening, justAfterMidnight));
    }
}
