using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class MediaSeekTargetTests
{
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(200);

    [Theory]
    [InlineData(0, 0)]
    [InlineData(25, 50)]
    [InlineData(50, 100)]
    [InlineData(100, 200)]
    public void TryCompute_NoSeekWindow_MapsPercent(double percent, double expectedSeconds)
    {
        Assert.True(MediaSeekTarget.TryCompute(Duration, TimeSpan.Zero, TimeSpan.Zero, percent, out var target));
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), target);
    }

    [Theory]
    [InlineData(-20, 0)] // percent below range clamps to 0%
    [InlineData(120, 200)]
    public void TryCompute_PercentOutsideRange_Clamps(double percent, double expectedSeconds)
    {
        Assert.True(MediaSeekTarget.TryCompute(Duration, TimeSpan.Zero, TimeSpan.Zero, percent, out var target));
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), target);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void TryCompute_UnknownDuration_CannotSeek(double durationSeconds)
    {
        Assert.False(MediaSeekTarget.TryCompute(
            TimeSpan.FromSeconds(durationSeconds), TimeSpan.Zero, TimeSpan.Zero, 50, out var target));
        Assert.Equal(TimeSpan.Zero, target);
    }

    [Fact]
    public void TryCompute_NaNPercent_CannotSeek()
    {
        Assert.False(MediaSeekTarget.TryCompute(Duration, TimeSpan.Zero, TimeSpan.Zero, double.NaN, out _));
    }

    [Fact]
    public void TryCompute_MinSeek_ClampsLowSide()
    {
        // Live window starts at 30s: 0% must land on 30s, not 0.
        Assert.True(MediaSeekTarget.TryCompute(Duration, TimeSpan.FromSeconds(30), TimeSpan.Zero, 0, out var target));
        Assert.Equal(TimeSpan.FromSeconds(30), target);
    }

    [Fact]
    public void TryCompute_MaxSeek_ClampsHighSide()
    {
        // Seekable window ends at 150s of 200s: 100% must land on 150s.
        Assert.True(MediaSeekTarget.TryCompute(Duration, TimeSpan.Zero, TimeSpan.FromSeconds(150), 100, out var target));
        Assert.Equal(TimeSpan.FromSeconds(150), target);
    }

    [Fact]
    public void TryCompute_InsideWindow_Untouched()
    {
        Assert.True(MediaSeekTarget.TryCompute(
            Duration, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(150), 50, out var target));
        Assert.Equal(TimeSpan.FromSeconds(100), target);
    }

    [Fact]
    public void TryCompute_InvalidBounds_Ignored()
    {
        // minSeek beyond duration is ignored (lo = 0); a maxSeek inside the
        // duration stays a valid ceiling even when paired with such an lo.
        Assert.True(MediaSeekTarget.TryCompute(
            Duration, TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(10), 100, out var target));
        Assert.Equal(TimeSpan.FromSeconds(10), target);

        Assert.True(MediaSeekTarget.TryCompute(
            Duration, TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(10), 0, out target));
        Assert.Equal(TimeSpan.Zero, target);

        // maxSeek beyond duration is ignored in favour of the duration itself.
        Assert.True(MediaSeekTarget.TryCompute(
            Duration, TimeSpan.Zero, TimeSpan.FromSeconds(300), 100, out target));
        Assert.Equal(Duration, target);
    }

    [Fact]
    public void TryCompute_InfinitePercent_ClampsToEnd()
    {
        Assert.True(MediaSeekTarget.TryCompute(
            Duration, TimeSpan.Zero, TimeSpan.Zero, double.PositiveInfinity, out var target));
        Assert.Equal(Duration, target);
    }
}
