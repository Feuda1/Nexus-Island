using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class MemoryFormatterTests
{
    private const ulong GB = 1024UL * 1024 * 1024;

    [Fact]
    public void ZeroTotal_ReturnsEmpty()
    {
        Assert.Equal("", MemoryFormatter.FormatFree(0, 0));
        Assert.Equal("", MemoryFormatter.FormatFree(5 * GB, 0));
    }

    [Fact]
    public void NormalCase_FreeIsTotalMinusUsed()
    {
        Assert.Equal("свободно 16.0 GB из 32.0 GB", MemoryFormatter.FormatFree(16 * GB, 32 * GB));
    }

    [Fact]
    public void FullyUsed_FreeIsZero()
    {
        Assert.Equal("свободно 0 B из 16.0 GB", MemoryFormatter.FormatFree(16 * GB, 16 * GB));
    }

    [Fact]
    public void UsedAboveTotal_ClampsToZeroFree()
    {
        Assert.Equal("свободно 0 B из 8.0 GB", MemoryFormatter.FormatFree(20 * GB, 8 * GB));
    }

    [Fact]
    public void SmallValues_UseSmallerUnits()
    {
        Assert.Equal("свободно 512.0 MB из 1.0 GB", MemoryFormatter.FormatFree(GB / 2, GB));
    }
}
