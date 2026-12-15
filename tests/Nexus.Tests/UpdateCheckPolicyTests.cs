using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class UpdateCheckPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private static long DaysAgo(double days) => Now.AddDays(-days).ToUnixTimeSeconds();

    [Fact]
    public void Disabled_NeverDue()
    {
        Assert.False(UpdateCheckPolicy.IsDue(false, false, 0, Now));
        Assert.False(UpdateCheckPolicy.IsDue(false, false, DaysAgo(30), Now));
    }

    [Fact]
    public void CheckInProgress_NeverDue()
    {
        Assert.False(UpdateCheckPolicy.IsDue(true, true, 0, Now));
        Assert.False(UpdateCheckPolicy.IsDue(true, true, DaysAgo(30), Now));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-100000)]
    public void NeverChecked_IsDue(long last)
    {
        Assert.True(UpdateCheckPolicy.IsDue(true, false, last, Now));
    }

    [Fact]
    public void RecentCheck_NotDue_Yet()
    {
        Assert.False(UpdateCheckPolicy.IsDue(true, false, DaysAgo(0.5), Now));
        Assert.False(UpdateCheckPolicy.IsDue(true, false, DaysAgo(2.9), Now));
        Assert.False(UpdateCheckPolicy.IsDue(true, false, Now.ToUnixTimeSeconds(), Now));
    }

    [Fact]
    public void OldCheck_IsDue()
    {
        Assert.True(UpdateCheckPolicy.IsDue(true, false, DaysAgo(3), Now));
        Assert.True(UpdateCheckPolicy.IsDue(true, false, DaysAgo(30), Now));
    }

    [Fact]
    public void FutureTimestamp_ClockSkew_NotDue()
    {
        Assert.False(UpdateCheckPolicy.IsDue(true, false, Now.AddDays(1).ToUnixTimeSeconds(), Now));
    }

    [Fact]
    public void UnrepresentableTimestamp_TreatedAsNeverChecked()
    {
        Assert.True(UpdateCheckPolicy.IsDue(true, false, long.MaxValue, Now));
    }

    [Fact]
    public void Stamp_RoundTripsThroughIsDue()
    {
        long stamped = UpdateCheckPolicy.Stamp(Now);
        Assert.Equal(Now.ToUnixTimeSeconds(), stamped);
        Assert.False(UpdateCheckPolicy.IsDue(true, false, stamped, Now));
        Assert.True(UpdateCheckPolicy.IsDue(true, false, stamped, Now.Add(UpdateCheckPolicy.Interval)));
    }
}
