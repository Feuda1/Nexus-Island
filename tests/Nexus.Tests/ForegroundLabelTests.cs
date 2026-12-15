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

    [Theory]
    [InlineData(0, "")]
    [InlineData(30, "")]
    [InlineData(59, "")]
    [InlineData(-5, "")]
    public void Duration_UnderOneMinute_ReturnsEmpty(double seconds, string expected)
    {
        Assert.Equal(expected, ForegroundLabel.FormatDuration(TimeSpan.FromSeconds(seconds)));
    }

    [Theory]
    [InlineData(1, "1 минута")]
    [InlineData(2, "2 минуты")]
    [InlineData(5, "5 минут")]
    [InlineData(11, "11 минут")]
    [InlineData(21, "21 минута")]
    [InlineData(22, "22 минуты")]
    [InlineData(25, "25 минут")]
    [InlineData(59, "59 минут")]
    public void Duration_Minutes_UsesPluralForms(int minutes, string expected)
    {
        Assert.Equal(expected, ForegroundLabel.FormatDuration(TimeSpan.FromMinutes(minutes)));
    }

    [Theory]
    [InlineData(60, "1 час")]
    [InlineData(61, "1 час 1 минута")]
    [InlineData(122, "2 часа 2 минуты")]
    [InlineData(125, "2 часа 5 минут")]
    [InlineData(300, "5 часов")]
    [InlineData(21 * 60, "21 час")]
    [InlineData(22 * 60 + 3, "22 часа 3 минуты")]
    [InlineData(24 * 60, "24 часа")]
    [InlineData(111 * 60, "111 часов")]
    [InlineData(112 * 60, "112 часов")]
    public void Duration_Hours_UsesPluralForms(int minutes, string expected)
    {
        Assert.Equal(expected, ForegroundLabel.FormatDuration(TimeSpan.FromMinutes(minutes)));
    }

    [Fact]
    public void Duration_FractionalMinutes_AreFloored()
    {
        Assert.Equal("1 минута", ForegroundLabel.FormatDuration(TimeSpan.FromSeconds(119)));
        Assert.Equal("59 минут", ForegroundLabel.FormatDuration(TimeSpan.FromSeconds(59 * 60 + 59)));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData("Spotify", "Spotify")]
    [InlineData("Spotify.exe", "Spotify")]
    [InlineData("chrome", "Chrome")]
    [InlineData("MSEdge", "Edge")]
    [InlineData("Microsoft.ZuneMusic_8wekyb3d8bbwe!App", "ZuneMusic")]
    [InlineData("Microsoft.ZuneMusic_8wekyb3d8bbwe", "ZuneMusic")]
    [InlineData("com.spotify.music", "com.spotify.music")]
    [InlineData("MyApp_hash", "MyApp_hash")]
    [InlineData("Discord", "Discord")]
    public void SourceApp_IsFormattedForDisplay(string? input, string expected)
    {
        Assert.Equal(expected, ForegroundLabel.FormatSourceApp(input));
    }
}
