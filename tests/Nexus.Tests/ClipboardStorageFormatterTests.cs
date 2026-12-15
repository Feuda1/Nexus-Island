using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

/// <summary>CLIP-10: "Хранилище: {size} · {N} запись/записи/записей" line.</summary>
public class ClipboardStorageFormatterTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-100)]
    public void NoEntries_HidesLine(int count)
    {
        Assert.Equal(string.Empty, ClipboardStorageFormatter.FormatLine(1024, count));
    }

    [Fact]
    public void SingleEntry_Singular()
    {
        Assert.Equal("Хранилище: 5 B · 1 запись",
            ClipboardStorageFormatter.FormatLine(5, 1));
    }

    [Theory]
    [InlineData(2, "записи")]
    [InlineData(3, "записи")]
    [InlineData(4, "записи")]
    [InlineData(5, "записей")]
    [InlineData(11, "записей")]
    [InlineData(21, "запись")]
    [InlineData(22, "записи")]
    [InlineData(25, "записей")]
    [InlineData(101, "запись")]
    [InlineData(111, "записей")]
    [InlineData(112, "записей")]
    [InlineData(122, "записи")]
    public void PluralForms(int count, string word)
    {
        string line = ClipboardStorageFormatter.FormatLine(2048, count);
        Assert.Equal($"Хранилище: 2.0 KB · {count} {word}", line);
    }

    [Fact]
    public void ZeroBytesWithEntries_StillReportsCount()
    {
        // Bytes can legitimately be 0 only if rows exist with empty payloads;
        // the count part is the honest signal, hidden-line rule keys on count.
        Assert.Equal("Хранилище: 0 B · 3 записи",
            ClipboardStorageFormatter.FormatLine(0, 3));
    }

    [Fact]
    public void LargeImageHistory_FormatsMegabytes()
    {
        ulong twelveMiB = 12UL * 1024 * 1024 + 400UL * 1024;
        Assert.Equal("Хранилище: 12.4 MB · 200 записей",
            ClipboardStorageFormatter.FormatLine(twelveMiB, 200));
    }
}
