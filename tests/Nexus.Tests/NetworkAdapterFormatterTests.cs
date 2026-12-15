using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class NetworkAdapterFormatterTests
{
    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData("Intel[R] Wi-Fi 6E AX211 160MHz", "Адаптер: Intel[R] Wi-Fi 6E AX211 160MHz")]
    [InlineData("  Ethernet  ", "Адаптер: Ethernet")]
    public void FormatDetailLine_BasicCases(string? instanceName, string expected)
    {
        Assert.Equal(expected, NetworkAdapterFormatter.FormatDetailLine(instanceName));
    }

    [Fact]
    public void FormatDetailLine_LongName_IsClampedWithEllipsis()
    {
        string longName = new string('a', 60);
        string result = NetworkAdapterFormatter.FormatDetailLine(longName);

        Assert.StartsWith("Адаптер: ", result);
        // Name part is clamped to 48 chars: 47 letters + ellipsis.
        Assert.Equal(48, result["Адаптер: ".Length..].Length);
        Assert.EndsWith("…", result);
    }

    [Fact]
    public void FormatDetailLine_ExactlyAtCap_IsNotClamped()
    {
        string name = new string('b', 48);
        Assert.Equal($"Адаптер: {name}", NetworkAdapterFormatter.FormatDetailLine(name));
    }
}
