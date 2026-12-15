using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

/// <summary>PLACEMENT-1: effective-monitor choice — manual vs follow probes.</summary>
public class ActiveMonitorPolicyTests
{
    [Theory]
    [InlineData(3, 0)]
    [InlineData(3, 1)]
    [InlineData(3, 2)]
    [InlineData(3, 99)] // clamped to last
    [InlineData(3, -5)] // clamped to first
    [InlineData(1, 5)]
    public void FollowOff_AlwaysClampedManual(int monitorCount, int manual)
    {
        int expected = Math.Clamp(manual, 0, monitorCount - 1);
        Assert.Equal(expected, ActiveMonitorPolicy.Pick(monitorCount, manual, 2, 0, followActiveMonitor: false));
    }

    [Fact]
    public void FollowOn_ForegroundWinsOverCursorAndManual()
    {
        Assert.Equal(2, ActiveMonitorPolicy.Pick(3, 0, foregroundIndex: 2, cursorIndex: 1, followActiveMonitor: true));
    }

    [Fact]
    public void FollowOn_CursorIsTheFallbackSignal()
    {
        Assert.Equal(1, ActiveMonitorPolicy.Pick(3, 0, foregroundIndex: null, cursorIndex: 1, followActiveMonitor: true));
    }

    [Fact]
    public void FollowOn_NoSignals_KeepsManual()
    {
        Assert.Equal(1, ActiveMonitorPolicy.Pick(3, 1, foregroundIndex: null, cursorIndex: null, followActiveMonitor: true));
    }

    [Theory]
    [InlineData(3)]   // out of range high
    [InlineData(-1)]  // negative
    public void FollowOn_OutOfRangeForeground_FallsToCursor(int foreground)
    {
        Assert.Equal(2, ActiveMonitorPolicy.Pick(3, 0, foreground, cursorIndex: 2, followActiveMonitor: true));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(-1)]
    public void FollowOn_OutOfRangeSignals_FallToManual(int bogus)
    {
        Assert.Equal(1, ActiveMonitorPolicy.Pick(3, 1, bogus, bogus, followActiveMonitor: true));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    public void NoMonitors_ReturnsZero(int monitorCount)
    {
        Assert.Equal(0, ActiveMonitorPolicy.Pick(monitorCount, 2, 1, 1, followActiveMonitor: true));
        Assert.Equal(0, ActiveMonitorPolicy.Pick(monitorCount, 2, null, null, followActiveMonitor: false));
    }

    [Fact]
    public void SettingsSanitized_CarriesFollowFlag()
    {
        var on = new IslandSettings { FollowActiveMonitor = true };
        Assert.True(on.Sanitized().FollowActiveMonitor);

        var off = new IslandSettings();
        Assert.False(off.Sanitized().FollowActiveMonitor); // default off: pinned manual monitor
    }
}
