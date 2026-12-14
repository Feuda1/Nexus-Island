using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class ForegroundLabelTests
{
    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    public void Blank_ReturnsEmpty(string? input, string expected)
    {
        Assert.Equal(expected, ForegroundLabel.Format(input));
    }

    [Theory]
    [InlineData("chrome", "Chrome")]
    [InlineData("Chrome.EXE", "Chrome")]
    [InlineData("explorer", "Проводник")]
    [InlineData("Code", "VS Code")]
    [InlineData("devenv", "Visual Studio")]
    public void KnownNames_MapToFriendlyLabels(string input, string expected)
    {
        Assert.Equal(expected, ForegroundLabel.Format(input));
    }

    [Fact]
    public void PathAndExtension_AreStripped()
    {
        Assert.Equal("Проводник", ForegroundLabel.Format(@"C:\Windows\explorer.exe"));
        Assert.Equal("my-editor", ForegroundLabel.Format("/usr/bin/my-editor"));
        Assert.Equal("MyApp", ForegroundLabel.Format("MyApp.exe"));
    }

    [Fact]
    public void UnknownNames_KeepOriginalCasing()
    {
        Assert.Equal("MyCustomApp", ForegroundLabel.Format("MyCustomApp"));
        Assert.Equal("приложение", ForegroundLabel.Format("приложение"));
    }

    [Fact]
    public void ControlAndPunctuationChars_AreRemoved()
    {
        Assert.Equal("weirdname", ForegroundLabel.Format("weird\tna\nme!"));
        Assert.Equal("a b", ForegroundLabel.Format("  a   b  "));
        Assert.Equal("", ForegroundLabel.Format("!!!"));
        Assert.Equal("", ForegroundLabel.Format("."));
    }

    [Fact]
    public void LongNames_TruncatedTo32()
    {
        string longName = new string('x', 60);
        string label = ForegroundLabel.Format(longName);
        Assert.Equal(32, label.Length);
    }
}
