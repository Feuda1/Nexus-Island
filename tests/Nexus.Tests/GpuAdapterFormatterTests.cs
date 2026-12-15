using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

/// <summary>SYS-10: GPU detail line "Видеокарта: {name}" (mirrors SYS-7 network line).</summary>
public class GpuAdapterFormatterTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankName_IsHidden(string? name)
    {
        Assert.Equal(string.Empty, GpuAdapterFormatter.FormatDetailLine(name));
    }

    [Fact]
    public void NormalName_IsPrefixed()
    {
        Assert.Equal("Видеокарта: NVIDIA GeForce RTX 3070 Ti",
            GpuAdapterFormatter.FormatDetailLine("NVIDIA GeForce RTX 3070 Ti"));
    }

    [Fact]
    public void SurroundingWhitespace_IsTrimmed()
    {
        Assert.Equal("Видеокарта: Intel(R) UHD Graphics 770",
            GpuAdapterFormatter.FormatDetailLine("  Intel(R) UHD Graphics 770\t"));
    }

    [Fact]
    public void OverlongName_IsClampedWithEllipsis()
    {
        string longName = new('X', 60);
        string line = GpuAdapterFormatter.FormatDetailLine(longName);

        // 47 chars + ellipsis: the visible name never exceeds 48 symbols.
        Assert.Equal("Видеокарта: " + new string('X', 47) + "…", line);
    }

    [Fact]
    public void ExactlyMaxLength_IsKeptVerbatim()
    {
        string name = new('Y', 48);
        Assert.Equal("Видеокарта: " + name, GpuAdapterFormatter.FormatDetailLine(name));
    }

    [Fact]
    public void OneOverMaxLength_IsClamped()
    {
        string name = new('Z', 49);
        Assert.Equal("Видеокарта: " + new string('Z', 47) + "…",
            GpuAdapterFormatter.FormatDetailLine(name));
    }

    // SYS-11: dedicated-memory suffix.

    [Fact]
    public void KnownMemory_IsAppended()
    {
        ulong eightGiB = 8UL * 1024 * 1024 * 1024;
        Assert.Equal("Видеокарта: NVIDIA GeForce RTX 3070 Ti · 8.0 GB",
            GpuAdapterFormatter.FormatDetailLine("NVIDIA GeForce RTX 3070 Ti", eightGiB));
    }

    [Theory]
    [InlineData(null)]
    [InlineData((ulong)0)]
    public void UnknownOrSharedMemory_HasNoSuffix(ulong? bytes)
    {
        // 0 = shared-only iGPU / driver reported nothing: never "· 0 B".
        Assert.Equal("Видеокарта: Intel(R) UHD Graphics 770",
            GpuAdapterFormatter.FormatDetailLine("Intel(R) UHD Graphics 770", bytes));
    }

    [Fact]
    public void MemorySuffix_SurvivesNameClamp()
    {
        ulong fourGiB = 4UL * 1024 * 1024 * 1024;
        string longName = new('X', 60);
        Assert.Equal("Видеокарта: " + new string('X', 47) + "… · 4.0 GB",
            GpuAdapterFormatter.FormatDetailLine(longName, fourGiB));
    }

    [Fact]
    public void BlankName_SuppressesMemoryToo()
    {
        Assert.Equal(string.Empty,
            GpuAdapterFormatter.FormatDetailLine("  ", 8UL * 1024 * 1024 * 1024));
    }
}
