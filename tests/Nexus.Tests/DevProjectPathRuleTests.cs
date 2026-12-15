using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

/// <summary>DEV-7: folder shape rule — absolute only, no drive roots, always safe.</summary>
public class DevProjectPathRuleTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\"\"")]
    public void Blank_BecomesAutoDiscover(string? path)
    {
        Assert.Equal(string.Empty, DevProjectPathRule.Sanitize(path));
    }

    [Fact]
    public void AbsolutePath_IsNormalized()
    {
        Assert.Equal(@"E:\Projects\NexusIsland",
            DevProjectPathRule.Sanitize(@"E:\Projects\NexusIsland\"));
        Assert.Equal(@"E:\Projects\Other",
            DevProjectPathRule.Sanitize(@"E:\Projects\.\Other"));
        Assert.Equal(@"E:\Projects\Other",
            DevProjectPathRule.Sanitize(@"E:\Projects\Sub\..\Other"));
    }

    [Fact]
    public void SurroundingQuotes_AreStripped()
    {
        Assert.Equal(@"E:\Projects\NexusIsland",
            DevProjectPathRule.Sanitize("\"E:\\Projects\\NexusIsland\""));
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"C:")]
    [InlineData("relative/path")]
    [InlineData(@"\just-rooted")]
    [InlineData("repo")]
    public void RelativeOrRoot_BecomesAutoDiscover(string path)
    {
        Assert.Equal(string.Empty, DevProjectPathRule.Sanitize(path));
    }

    [Fact]
    public void IllegalCharacters_BecomeAutoDiscoverInsteadOfThrowing()
    {
        // GetFullPath throws on these — the rule must degrade, not crash settings load.
        Assert.Equal(string.Empty, DevProjectPathRule.Sanitize("E:\\bad<path>\"name"));
    }

    [Fact]
    public void OverlongPath_BecomesAutoDiscover()
    {
        string longPath = @"E:\" + new string('a', 300);
        Assert.Equal(string.Empty, DevProjectPathRule.Sanitize(longPath));
    }

    [Theory]
    [InlineData(@"E:\foo:bar")]
    [InlineData(@"\\?\E:\Projects\Other")]
    public void SecondColon_BecomesAutoDiscover(string path)
    {
        // Review: only the drive colon at index 1 is exempt — ADS shapes and
        // extended-length prefixes (second colon / '?') must not slip through.
        Assert.Equal(string.Empty, DevProjectPathRule.Sanitize(path));
    }

    [Fact]
    public void CollapseToRoot_BecomesAutoDiscover()
    {
        Assert.Equal(string.Empty, DevProjectPathRule.Sanitize(@"E:\a\.."));
        Assert.Equal(string.Empty, DevProjectPathRule.Sanitize(@"E:\a\..\"));
    }

    [Fact]
    public void UncPath_AcceptedButShareRootRejected()
    {
        Assert.Equal(@"\\server\share\repo", DevProjectPathRule.Sanitize(@"\\server\share\repo"));
        Assert.Equal(string.Empty, DevProjectPathRule.Sanitize(@"\\server\share\"));
        Assert.Equal(string.Empty, DevProjectPathRule.Sanitize(@"\\server\share"));
    }

    [Fact]
    public void LengthBoundary_260Accepted_261Rejected()
    {
        string at260 = @"E:\" + new string('a', 257);
        Assert.Equal(260, at260.Length);
        Assert.Equal(at260, DevProjectPathRule.Sanitize(at260));

        string at261 = @"E:\" + new string('a', 258);
        Assert.Equal(string.Empty, DevProjectPathRule.Sanitize(at261));
    }

    [Fact]
    public void RedundantSegments_CollapsingUnderCap_AreAccepted()
    {
        // Review: length enforced after normalization — "E:\Projects\.\.\…\Other"
        // is >260 raw but normalizes to a short valid path.
        string redundant = @"E:\Projects" + string.Concat(Enumerable.Repeat(@"\.", 150)) + @"\Other";
        Assert.True(redundant.Length > DevProjectPathRule.MaxLength);
        Assert.Equal(@"E:\Projects\Other", DevProjectPathRule.Sanitize(redundant));
    }

    [Fact]
    public void SettingsSanitized_CarriesTheRule()
    {
        var settings = new IslandSettings { DevProjectPath = @"  E:\Projects\Other  " };
        Assert.Equal(@"E:\Projects\Other", settings.Sanitized().DevProjectPath);

        var bad = new IslandSettings { DevProjectPath = "relative" };
        Assert.Equal(string.Empty, bad.Sanitized().DevProjectPath);
    }
}
