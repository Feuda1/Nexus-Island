using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class DurationFormatterTests
{
    [Theory]
    [InlineData(0, "")]
    [InlineData(0.5, "")]
    [InlineData(-30, "")]
    public void ZeroOrNegative_ReturnsEmpty(double seconds, string expected)
    {
        Assert.Equal(expected, DurationFormatter.Format(TimeSpan.FromSeconds(seconds)));
    }

    [Theory]
    [InlineData(1, "1 сек")]
    [InlineData(45, "45 сек")]
    public void UnderOneMinute_ShowsSeconds(int seconds, string expected)
    {
        Assert.Equal(expected, DurationFormatter.Format(TimeSpan.FromSeconds(seconds)));
    }

    [Theory]
    [InlineData(1, "1 мин")]
    [InlineData(59, "59 мин")]
    [InlineData(60, "1 ч")]
    [InlineData(61, "1 ч 1 мин")]
    [InlineData(5 * 60 + 12, "5 ч 12 мин")]
    [InlineData(23 * 60 + 59, "23 ч 59 мин")]
    [InlineData(24 * 60, "1 д 0 ч")]
    [InlineData(24 * 60 + 3 * 60, "1 д 3 ч")]
    [InlineData(24 * 60 + 4 * 60 + 5, "1 д 4 ч 5 мин")]
    [InlineData(3 * 24 * 60 + 4 * 60, "3 д 4 ч")]
    public void MinutesToDays_FormatCompactly(int minutes, string expected)
    {
        Assert.Equal(expected, DurationFormatter.Format(TimeSpan.FromMinutes(minutes)));
    }

    [Fact]
    public void FractionalMinutes_AreFloored()
    {
        Assert.Equal("1 мин", DurationFormatter.Format(TimeSpan.FromSeconds(119)));
        Assert.Equal("1 ч 1 мин", DurationFormatter.Format(TimeSpan.FromSeconds(61 * 60 + 59)));
    }
}
