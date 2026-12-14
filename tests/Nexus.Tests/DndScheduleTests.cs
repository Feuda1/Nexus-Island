using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class DndScheduleTests
{
    [Fact]
    public void SameDayWindow_StartInclusiveEndExclusive()
    {
        // 09:00-18:00
        Assert.True(DndSchedule.IsActive(9 * 60, 9 * 60, 18 * 60));
        Assert.True(DndSchedule.IsActive(17 * 60 + 59, 9 * 60, 18 * 60));
        Assert.False(DndSchedule.IsActive(18 * 60, 9 * 60, 18 * 60));
        Assert.False(DndSchedule.IsActive(8 * 60 + 59, 9 * 60, 18 * 60));
    }

    [Fact]
    public void OvernightWindow_WrapsPastMidnight()
    {
        // 22:00-08:00
        Assert.True(DndSchedule.IsActive(22 * 60, 22 * 60, 8 * 60));
        Assert.True(DndSchedule.IsActive(23 * 60 + 30, 22 * 60, 8 * 60));
        Assert.True(DndSchedule.IsActive(0, 22 * 60, 8 * 60));
        Assert.True(DndSchedule.IsActive(7 * 60 + 59, 22 * 60, 8 * 60));
        Assert.False(DndSchedule.IsActive(8 * 60, 22 * 60, 8 * 60));
        Assert.False(DndSchedule.IsActive(12 * 60, 22 * 60, 8 * 60));
        Assert.False(DndSchedule.IsActive(21 * 60 + 59, 22 * 60, 8 * 60));
    }

    [Fact]
    public void ZeroLengthWindow_NeverActive()
    {
        Assert.False(DndSchedule.IsActive(9 * 60, 9 * 60, 9 * 60));
        Assert.False(DndSchedule.IsActive(0, 0, 0));
    }

    [Fact]
    public void OutOfRangeMinutes_NormalizedModuloDay()
    {
        Assert.True(DndSchedule.IsActive(24 * 60 + 10, 0, 60)); // 00:10 next day
        Assert.True(DndSchedule.IsActive(-30, 23 * 60, 60)); // 23:30 previous day
        Assert.False(DndSchedule.IsActive(1440 + 8 * 60, 22 * 60, 8 * 60)); // exactly end
    }

    [Fact]
    public void Format_RendersZeroPaddedHHMM()
    {
        Assert.Equal("22:00", DndSchedule.Format(22 * 60));
        Assert.Equal("08:05", DndSchedule.Format(8 * 60 + 5));
        Assert.Equal("00:00", DndSchedule.Format(1440));
        Assert.Equal("23:59", DndSchedule.Format(-1));
    }

    [Fact]
    public void Defaults_AreNightWindow()
    {
        Assert.Equal(22 * 60, DndSchedule.DefaultStartMinutes);
        Assert.Equal(8 * 60, DndSchedule.DefaultEndMinutes);
        Assert.True(DndSchedule.IsActive(2 * 60, DndSchedule.DefaultStartMinutes, DndSchedule.DefaultEndMinutes));
    }
}
