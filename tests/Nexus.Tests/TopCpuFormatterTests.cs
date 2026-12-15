using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class TopCpuFormatterTests
{
    private static ProcessInfo P(string name, double cpu, ulong ws = 1_000_000) => new(name, cpu, ws);

    [Fact]
    public void PickTopCpu_EmptyOrNull_IsNull()
    {
        Assert.Null(TopCpuFormatter.PickTopCpu(null));
        Assert.Null(TopCpuFormatter.PickTopCpu(Array.Empty<ProcessInfo>()));
    }

    [Fact]
    public void PickTopCpu_BelowThreshold_IsNull()
    {
        Assert.Null(TopCpuFormatter.PickTopCpu(new[] { P("idle-ish", 0.4), P("quiet", 0.99) }));
    }

    [Fact]
    public void PickTopCpu_ExactlyAtThreshold_Wins()
    {
        var top = TopCpuFormatter.PickTopCpu(new[] { P("busy", 1.0) });
        Assert.NotNull(top);
        Assert.Equal("busy", top.Name);
    }

    [Fact]
    public void PickTopCpu_HighestCpuWins()
    {
        var top = TopCpuFormatter.PickTopCpu(new[]
        {
            P("mid", 5), P("loudest", 42), P("low", 2),
        });
        Assert.Equal("loudest", top!.Name);
    }

    [Theory]
    [InlineData("Idle")]
    [InlineData("System")]
    [InlineData("Registry")]
    [InlineData("Memory Compression")]
    [InlineData("Secure System")]
    [InlineData("System Interrupts")]
    [InlineData("  system  ")]
    public void PickTopCpu_ExcludedKernelNames_NeverWin(string excluded)
    {
        var top = TopCpuFormatter.PickTopCpu(new[]
        {
            P(excluded, 99), P("real-app", 3),
        });
        Assert.Equal("real-app", top!.Name);
    }

    [Fact]
    public void PickTopCpu_TieOnCpu_BiggerWorkingSetWins()
    {
        var top = TopCpuFormatter.PickTopCpu(new[]
        {
            P("small", 10, 100), P("big", 10, 9_000_000),
        });
        Assert.Equal("big", top!.Name);
    }

    [Fact]
    public void PickTopCpu_TieOnCpuAndSize_NameAscending()
    {
        var top = TopCpuFormatter.PickTopCpu(new[]
        {
            P("zeta", 10, 100), P("alpha", 10, 100),
        });
        Assert.Equal("alpha", top!.Name);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(-3)]
    public void PickTopCpu_NonFiniteOrNegative_IsIgnored(double cpu)
    {
        Assert.Null(TopCpuFormatter.PickTopCpu(new[] { P("weird", cpu) }));
    }

    [Fact]
    public void FormatTopCpuLine_NullOrExcluded_IsEmpty()
    {
        Assert.Equal(string.Empty, TopCpuFormatter.FormatTopCpuLine(null));
        Assert.Equal(string.Empty, TopCpuFormatter.FormatTopCpuLine(P("System", 88)));
        Assert.Equal(string.Empty, TopCpuFormatter.FormatTopCpuLine(P("quiet", 0.2)));
    }

    [Theory]
    [InlineData(12.4, "Топ по CPU: chrome 12%")]
    [InlineData(12.6, "Топ по CPU: chrome 13%")]
    [InlineData(100.0, "Топ по CPU: chrome 100%")]
    public void FormatTopCpuLine_Winner_RendersNameAndRoundedPercent(double cpu, string expected)
    {
        Assert.Equal(expected, TopCpuFormatter.FormatTopCpuLine(P("chrome", cpu)));
    }

    [Fact]
    public void PickTopCpu_NullEntryAndBlankName_AreIgnored()
    {
        var list = new List<ProcessInfo> { null!, P("   ", 50), P("real", 4) };
        var top = TopCpuFormatter.PickTopCpu(list);
        Assert.Equal("real", top!.Name);
    }

    [Fact]
    public void IsExcluded_MatchesPickerRules()
    {
        Assert.True(TopCpuFormatter.IsExcluded("System"));
        Assert.True(TopCpuFormatter.IsExcluded("  idle  "));
        Assert.False(TopCpuFormatter.IsExcluded("svchost"));
        Assert.False(TopCpuFormatter.IsExcluded(null));
        Assert.False(TopCpuFormatter.IsExcluded(""));
    }
}
