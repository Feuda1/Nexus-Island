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

public class BatteryFormatterTests
{
    [Fact]
    public void UnknownOrNonPositive_ReturnsEmpty()
    {
        Assert.Equal("", BatteryFormatter.FormatRemaining(null));
        Assert.Equal("", BatteryFormatter.FormatRemaining(TimeSpan.Zero));
        Assert.Equal("", BatteryFormatter.FormatRemaining(TimeSpan.FromMinutes(-5)));
    }

    [Theory]
    [InlineData(1, "~1 мин")]
    [InlineData(45, "~45 мин")]
    [InlineData(59, "~59 мин")]
    [InlineData(60, "~1 ч 0 мин")]
    [InlineData(130, "~2 ч 10 мин")]
    [InlineData(24 * 60, "~24 ч 0 мин")]
    public void Remaining_FormatsCompactly(int minutes, string expected)
    {
        Assert.Equal(expected, BatteryFormatter.FormatRemaining(TimeSpan.FromMinutes(minutes)));
    }

    [Fact]
    public void FractionalMinutes_AreFloored()
    {
        Assert.Equal("~1 мин", BatteryFormatter.FormatRemaining(TimeSpan.FromSeconds(119)));
    }

    [Theory]
    [InlineData(49 * 60, "")]     // beyond the 48h plausibility cap
    [InlineData(24 * 60, "~24 ч 0 мин")]
    [InlineData(48 * 60, "~48 ч 0 мин")]
    public void AbsurdValues_AreUnknown_AtCapBoundaryStillWorks(int minutes, string expected)
    {
        Assert.Equal(expected, BatteryFormatter.FormatRemaining(TimeSpan.FromMinutes(minutes)));
    }

    [Fact]
    public void GarbageHugeSpan_IsUnknown()
    {
        // 0xFFFFFFFE seconds ≈ 136 years — a broken-driver sentinel cousin.
        Assert.Equal("", BatteryFormatter.FormatRemaining(TimeSpan.FromSeconds(uint.MaxValue - 1)));
        Assert.Equal("", BatteryFormatter.FormatRemaining(TimeSpan.FromSeconds(30)));
    }
}

public class DriveListFormatterTests
{
    private static DriveUsage D(string name, double pct) => new(name, pct);

    [Fact]
    public void NullOrEmpty_ReturnsEmptyLines()
    {
        Assert.Equal("", DriveListFormatter.FormatLines(null));
        Assert.Equal("", DriveListFormatter.FormatLines(Array.Empty<DriveUsage>()));
        Assert.Equal(0, DriveListFormatter.OrderAndCap(null).Count);
    }

    [Fact]
    public void OrdersFullestFirst_CapsAtTwo()
    {
        var ordered = DriveListFormatter.OrderAndCap(new[]
        {
            D("C", 44), D("D", 81), D("E", 12), D("F", 95), D("G", 60),
        });
        Assert.Equal(new[] { "F", "D" }, ordered.Select(d => d.Name).ToArray());
    }

    [Fact]
    public void TiesBreakByName()
    {
        // Equal percents: name order decides; cap 2 keeps A, M.
        var ordered = DriveListFormatter.OrderAndCap(new[] { D("Z", 50), D("A", 50), D("M", 50) });
        Assert.Equal(new[] { "A", "M" }, ordered.Select(d => d.Name).ToArray());
    }

    [Fact]
    public void BlankNamesAndNullElementsAreDropped()
    {
        var ordered = DriveListFormatter.OrderAndCap(new DriveUsage[] { D("", 99), null!, D(" ", 88), D("C", 10) });
        Assert.Single(ordered);
        Assert.Equal("C", ordered[0].Name);
    }

    [Fact]
    public void FormatLines_RendersOneLinePerDrive()
    {
        Assert.Equal(
            "Диск D: занято 81%\nДиск C: занято 44%",
            DriveListFormatter.FormatLines(new[] { D("C", 44.4), D("D", 81.2) }));
    }
}
