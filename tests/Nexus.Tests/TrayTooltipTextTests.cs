using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class TrayTooltipTextTests
{
    [Fact]
    public void Format_KnownVersion_AppendsVersion()
    {
        Assert.Equal("Nexus Island v0.1.0", TrayTooltipText.Format("0.1.0"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Format_UnusableVersion_FallsBackToCurrent(string? version)
    {
        Assert.Equal($"Nexus Island v{AppVersionInfo.Current}", TrayTooltipText.Format(version));
    }

    [Fact]
    public void Format_WhitespaceOnlyControlChars_FallsBackToCurrent()
    {
        string version = string.Concat((char)0x09, (char)0x0A); // tab + LF only
        Assert.Equal($"Nexus Island v{AppVersionInfo.Current}", TrayTooltipText.Format(version));
    }

    [Fact]
    public void Format_ControlCharsInVersion_BecomeSpaces()
    {
        string version = "1.0" + (char)0x01 + (char)0x02;
        string result = TrayTooltipText.Format(version);
        Assert.Equal("Nexus Island v1.0", result);
        Assert.DoesNotContain(result, c => char.IsControl(c));
    }

    [Fact]
    public void Format_CrLfInVersion_BecomeSpacesAndTrimmed()
    {
        // CR/LF are control characters: replaced, then surrounding spaces trimmed.
        string version = string.Concat((char)0x0D, (char)0x0A, "1.2.3", (char)0x0D, (char)0x0A);
        string result = TrayTooltipText.Format(version);
        Assert.Equal("Nexus Island v1.2.3", result);
        Assert.DoesNotContain(result, c => char.IsControl(c));
    }

    [Fact]
    public void Format_ExactlyAtLimit_NotTruncated()
    {
        // "Nexus Island v" = 14 chars; version of 49 chars => 63 total.
        string version = new('1', 49);
        string result = TrayTooltipText.Format(version);
        Assert.Equal(63, result.Length);
        Assert.EndsWith(version, result);
        Assert.DoesNotContain("…", result);
    }

    [Fact]
    public void Format_OverLimit_TruncatedTo63WithEllipsis()
    {
        string version = new('1', 60);
        string result = TrayTooltipText.Format(version);
        Assert.Equal(63, result.Length);
        Assert.EndsWith("…", result);
        Assert.StartsWith("Nexus Island v111", result);
    }

    [Fact]
    public void Format_VeryLongVersion_Still63()
    {
        string result = TrayTooltipText.Format(new string('9', 500));
        Assert.Equal(63, result.Length);
    }

    [Fact]
    public void Format_NonWhitespaceControlsOnly_FallsBackToCurrent()
    {
        // 0x01/0x02 are not whitespace: first branch does not fire; replacement +
        // trim empties the string, so the second fallback must kick in.
        string version = string.Concat((char)0x01, (char)0x02);
        Assert.Equal($"Nexus Island v{AppVersionInfo.Current}", TrayTooltipText.Format(version));
    }

    [Fact]
    public void Format_InteriorControl_BecomesSpace()
    {
        string version = "1" + (char)0x01 + "2";
        Assert.Equal("Nexus Island v1 2", TrayTooltipText.Format(version));
    }

    [Fact]
    public void Format_OneOverLimit_TruncatedTo63WithEllipsis()
    {
        // "Nexus Island v" = 14 chars; version of 50 chars => 64 total.
        string version = new('1', 50);
        string result = TrayTooltipText.Format(version);
        Assert.Equal(63, result.Length);
        Assert.EndsWith("…", result);
        Assert.StartsWith("Nexus Island v" + new string('1', 48), result);
    }

    [Fact]
    public void Format_SurrogatePairAtCut_NeverSplit()
    {
        // One ASCII char before the emoji run shifts pair boundaries so the
        // naive cut lands on a high surrogate; result must stay well-formed.
        string emoji = char.ConvertFromUtf32(0x1F600);
        string version = "x" + string.Concat(Enumerable.Repeat(emoji, 30));
        string result = TrayTooltipText.Format(version);
        Assert.True(result.Length <= TrayTooltipText.MaxLength);
        Assert.EndsWith("…", result);
        for (int i = 0; i < result.Length; i++)
        {
            if (char.IsHighSurrogate(result[i]))
            {
                Assert.True(i + 1 < result.Length && char.IsLowSurrogate(result[i + 1]),
                    "unpaired high surrogate in result");
            }
            if (char.IsLowSurrogate(result[i]))
            {
                Assert.True(i > 0 && char.IsHighSurrogate(result[i - 1]),
                    "unpaired low surrogate in result");
            }
        }
    }

    [Fact]
    public void Format_CurrentIsUsable()
    {
        string result = TrayTooltipText.Format(AppVersionInfo.Current);
        Assert.Equal($"Nexus Island v{AppVersionInfo.Current}", result);
        Assert.True(result.Length <= TrayTooltipText.MaxLength);
    }
}
