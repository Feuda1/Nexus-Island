using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

/// <summary>LAU-3: selection arithmetic — clamped, no wrap-around.</summary>
public class LauncherSelectionTests
{
    [Theory]
    [InlineData(0, 8, 0)]
    [InlineData(3, 8, 3)]
    [InlineData(7, 8, 7)]
    [InlineData(99, 8, 7)]  // stale index past the end (query shrank the list)
    [InlineData(-4, 8, 0)]
    [InlineData(5, 0, 0)]   // empty list → "no row" sentinel 0
    [InlineData(5, -1, 0)]
    public void Clamp_StaysInBounds(int index, int count, int expected)
    {
        Assert.Equal(expected, LauncherSelection.Clamp(index, count));
    }

    [Theory]
    [InlineData(0, 1, 8, 1)]
    [InlineData(7, 1, 8, 7)]   // bottom end: no wrap to the top
    [InlineData(0, -1, 8, 0)]  // top end: no wrap to the bottom
    [InlineData(3, -1, 8, 2)]
    [InlineData(3, 10, 8, 7)]  // overshoot clamps
    [InlineData(0, 1, 0, 0)]   // empty list
    [InlineData(0, 1, 1, 0)]   // single row
    [InlineData(int.MaxValue, 1, 8, 7)]  // overflow must clamp, not wrap negative
    public void Move_ClampsWithoutWrapping(int index, int delta, int count, int expected)
    {
        Assert.Equal(expected, LauncherSelection.Move(index, delta, count));
    }
}
