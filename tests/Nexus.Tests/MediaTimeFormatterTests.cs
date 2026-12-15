using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class MediaTimeFormatterTests
{
    private static readonly DateTimeOffset Anchor = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(9, "0:09")]
    [InlineData(65, "1:05")]
    [InlineData(3599, "59:59")]
    [InlineData(3600, "1:00:00")]
    [InlineData(3723, "1:02:03")]
    public void Format_MinutesAndHoursForms(int seconds, string expected)
    {
        Assert.Equal(expected, MediaTimeFormatter.Format(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void Format_Negative_ClampsToZero()
    {
        Assert.Equal("0:00", MediaTimeFormatter.Format(TimeSpan.FromSeconds(-30)));
    }

    [Theory]
    [InlineData(765, 65, "-11:40")]
    [InlineData(65, 65, "-0:00")]
    [InlineData(0, 0, "-0:00")]
    [InlineData(60, 90, "-0:00")] // position beyond duration clamps, never positive-negative
    public void FormatRemaining_Scenarios(int durationSec, int positionSec, string expected)
    {
        Assert.Equal(expected, MediaTimeFormatter.FormatRemaining(
            TimeSpan.FromSeconds(durationSec), TimeSpan.FromSeconds(positionSec)));
    }

    [Theory]
    [InlineData(50, 100, 50.0)]
    [InlineData(0, 100, 0.0)]
    [InlineData(100, 100, 100.0)]
    [InlineData(150, 100, 100.0)]
    [InlineData(50, 0, 0.0)]
    public void Percent_ClampsAndHandlesUnknownDuration(double posSec, double durSec, double expected)
    {
        Assert.Equal(expected, MediaTimeFormatter.Percent(
            TimeSpan.FromSeconds(posSec), TimeSpan.FromSeconds(durSec)));
    }

    [Fact]
    public void ProjectPosition_Playing_AdvancesByElapsedTimesRate()
    {
        var projected = MediaTimeFormatter.ProjectPosition(
            position: TimeSpan.FromSeconds(60),
            duration: TimeSpan.FromSeconds(600),
            anchorUtc: Anchor,
            playbackRate: 1.0,
            isPlaying: true,
            now: Anchor.AddSeconds(30));

        Assert.Equal(TimeSpan.FromSeconds(90), projected);
    }

    [Fact]
    public void ProjectPosition_PlayingAtDoubleRate_AdvancesTwiceAsFast()
    {
        var projected = MediaTimeFormatter.ProjectPosition(
            TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(600), Anchor, 2.0, true, Anchor.AddSeconds(15));

        Assert.Equal(TimeSpan.FromSeconds(90), projected);
    }

    [Fact]
    public void ProjectPosition_Paused_ReturnsRawPosition()
    {
        var projected = MediaTimeFormatter.ProjectPosition(
            TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(600), Anchor, 1.0, false, Anchor.AddSeconds(30));

        Assert.Equal(TimeSpan.FromSeconds(60), projected);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    public void ProjectPosition_NonPositiveRate_KeepsRawPosition(double rate)
    {
        var projected = MediaTimeFormatter.ProjectPosition(
            TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(600), Anchor, rate, true, Anchor.AddSeconds(30));

        Assert.Equal(TimeSpan.FromSeconds(60), projected);
    }

    [Fact]
    public void ProjectPosition_NoAnchor_KeepsRawPosition()
    {
        var projected = MediaTimeFormatter.ProjectPosition(
            TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(600), null, 1.0, true, Anchor.AddSeconds(30));

        Assert.Equal(TimeSpan.FromSeconds(60), projected);
    }

    [Fact]
    public void ProjectPosition_ClampsAtDuration()
    {
        var projected = MediaTimeFormatter.ProjectPosition(
            TimeSpan.FromSeconds(590), TimeSpan.FromSeconds(600), Anchor, 1.0, true, Anchor.AddSeconds(60));

        Assert.Equal(TimeSpan.FromSeconds(600), projected);
    }

    [Fact]
    public void ProjectPosition_ClockSkewBackwards_KeepsRawPosition()
    {
        var projected = MediaTimeFormatter.ProjectPosition(
            TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(600), Anchor, 1.0, true, Anchor.AddSeconds(-30));

        Assert.Equal(TimeSpan.FromSeconds(60), projected);
    }

    [Fact]
    public void ProjectPosition_UnknownDuration_StillAdvances()
    {
        var projected = MediaTimeFormatter.ProjectPosition(
            TimeSpan.FromSeconds(60), TimeSpan.Zero, Anchor, 1.0, true, Anchor.AddSeconds(30));

        Assert.Equal(TimeSpan.FromSeconds(90), projected);
    }
}
