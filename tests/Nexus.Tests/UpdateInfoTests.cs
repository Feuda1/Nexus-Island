using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class VersionComparerTests
{
    [Fact]
    public void Compare_EqualStrings()
    {
        Assert.Equal(0, VersionComparer.Compare("0.1.0", "0.1.0"));
        Assert.Equal(0, VersionComparer.Compare("1.2.3", "1.2.3"));
    }

    [Fact]
    public void Compare_MissingPartsCountAsZero()
    {
        Assert.Equal(0, VersionComparer.Compare("0.1", "0.1.0"));
        Assert.Equal(0, VersionComparer.Compare("1", "1.0.0"));
    }

    [Fact]
    public void Compare_MajorMinorPatchOrdering()
    {
        Assert.True(VersionComparer.Compare("2.0", "10.0") < 0);
        Assert.True(VersionComparer.Compare("10.0", "2.0") > 0);
        Assert.True(VersionComparer.Compare("1.0.1", "1.0.0") > 0);
        Assert.True(VersionComparer.Compare("1.1.0", "1.0.9") > 0);
        Assert.True(VersionComparer.Compare("2.0.0", "1.9.9") > 0);
        Assert.True(VersionComparer.Compare("1.0.0", "1.0.1") < 0);
    }

    [Fact]
    public void Compare_NullTreatedAsZero()
    {
        Assert.True(VersionComparer.Compare(null, "0.0.1") < 0);
        Assert.True(VersionComparer.Compare("0.0.1", null) > 0);
        Assert.Equal(0, VersionComparer.Compare(null, null));
        Assert.Equal(0, VersionComparer.Compare("", "0"));
        Assert.Equal(0, VersionComparer.Compare("  ", "0.0.0"));
    }

    [Fact]
    public void Compare_PrereleaseOrdering()
    {
        Assert.True(VersionComparer.Compare("1.0.0-dev", "1.0.0-preview") < 0);
        Assert.True(VersionComparer.Compare("1.0.0-preview", "1.0.0-rc.1") < 0);
        Assert.True(VersionComparer.Compare("1.0.0-rc.1", "1.0.0") < 0);
        Assert.True(VersionComparer.Compare("1.0.0-dev", "1.0.0") < 0);
        Assert.True(VersionComparer.Compare("1.0.0", "1.0.0-rc.1") > 0);
    }

    [Fact]
    public void Compare_SameRankPrereleaseFallsBackToString()
    {
        Assert.True(VersionComparer.Compare("1.0.0-beta.1", "1.0.0-beta.2") < 0);
        Assert.True(VersionComparer.Compare("1.0.0-rc.2", "1.0.0-rc.1") > 0);
    }

    [Fact]
    public void Compare_PrereleaseNumericSegmentsCompareNumerically()
    {
        // Regression: lexical compare would order rc.10 < rc.2.
        Assert.True(VersionComparer.Compare("1.0.0-rc.10", "1.0.0-rc.2") > 0);
        Assert.True(VersionComparer.Compare("1.0.0-rc.2", "1.0.0-rc.10") < 0);
        Assert.True(VersionComparer.Compare("1.0.0-dev.10", "1.0.0-dev.2") > 0);
        Assert.Equal(0, VersionComparer.Compare("1.0.0-rc.02", "1.0.0-rc.2"));
        Assert.True(VersionComparer.Compare("1.0.0-alpha.1", "1.0.0-alpha.beta") < 0);
        Assert.True(VersionComparer.Compare("1.0.0-rc.1", "1.0.0-rc.1.1") < 0);
    }

    [Theory]
    [InlineData("0.1.0", true)]
    [InlineData("1.0.0-dev.2", true)]
    [InlineData("1", true)]
    [InlineData("1.0.0-rc.1", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("   ", false)]
    [InlineData("v1.0", false)] // must start with a digit
    [InlineData("1..0", false)]
    [InlineData("-1.0", false)]
    [InlineData("1.0-", false)]
    [InlineData("1.0.", false)]
    [InlineData("1.0 ", false)] // no trimming: trailing space is an invalid char
    [InlineData(" 1.0", false)]
    [InlineData("1.0/beta", false)]
    [InlineData("x", false)]
    public void IsValid_Cases(string? version, bool expected)
    {
        Assert.Equal(expected, VersionComparer.IsValid(version));
    }
}

public class UpdateManifestParserTests
{
    [Fact]
    public void TryParse_FullValidManifest()
    {
        const string json = """
            {
              "version": "0.2.0",
              "channel": "preview",
              "url": "https://example.com/NexusIsland-0.2.0.zip",
              "sha256": "abc123",
              "notes": "New stuff"
            }
            """;

        Assert.True(UpdateManifestParser.TryParse(json, out var manifest));
        Assert.NotNull(manifest);
        Assert.Equal("0.2.0", manifest.Version);
        Assert.Equal(UpdateChannel.Preview, manifest.Channel);
        Assert.Equal("https://example.com/NexusIsland-0.2.0.zip", manifest.Url);
        Assert.Equal("abc123", manifest.Sha256);
        Assert.Equal("New stuff", manifest.Notes);
    }

    [Fact]
    public void TryParse_VersionOnlyDefaults()
    {
        Assert.True(UpdateManifestParser.TryParse("""{"version":"1.0.0"}""", out var manifest));
        Assert.NotNull(manifest);
        Assert.Equal("1.0.0", manifest.Version);
        Assert.Equal(UpdateChannel.Stable, manifest.Channel);
        Assert.Null(manifest.Url);
        Assert.Null(manifest.Sha256);
        Assert.Null(manifest.Notes);
    }

    [Theory]
    [InlineData("PREVIEW", UpdateChannel.Preview)]
    [InlineData("Preview", UpdateChannel.Preview)]
    [InlineData("dev", UpdateChannel.Dev)]
    [InlineData("DEV", UpdateChannel.Dev)]
    [InlineData("stable", UpdateChannel.Stable)]
    [InlineData("bogus", UpdateChannel.Stable)]
    public void TryParse_ChannelCaseInsensitive(string channel, UpdateChannel expected)
    {
        string json = $$"""{"version":"1.0.0","channel":"{{channel}}"}""";

        Assert.True(UpdateManifestParser.TryParse(json, out var manifest));
        Assert.NotNull(manifest);
        Assert.Equal(expected, manifest.Channel);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("[1,2,3]")]
    [InlineData("""{"url":"https://example.com/x.zip"}""")]
    [InlineData("""{"version":""}""")]
    [InlineData("""{"version":"  "}""")]
    [InlineData("""{"version":"x"}""")]
    [InlineData("""{"version":"v1.0"}""")]
    [InlineData("""{"version":123}""")]
    public void TryParse_InvalidInputReturnsFalse(string? json)
    {
        Assert.False(UpdateManifestParser.TryParse(json, out var manifest));
        Assert.Null(manifest);
    }

    [Fact]
    public void TryParse_NonStringOptionalFieldsIgnored()
    {
        const string json = """{"version":"1.0.0","url":123,"sha256":true,"notes":null}""";

        Assert.True(UpdateManifestParser.TryParse(json, out var manifest));
        Assert.NotNull(manifest);
        Assert.Null(manifest.Url);
        Assert.Null(manifest.Sha256);
        Assert.Null(manifest.Notes);
    }

    [Fact]
    public void TryParse_BlankOptionalFieldsBecomeNull()
    {
        const string json = """{"version":"1.0.0","url":"  ","sha256":"","notes":" "}""";

        Assert.True(UpdateManifestParser.TryParse(json, out var manifest));
        Assert.NotNull(manifest);
        Assert.Null(manifest.Url);
        Assert.Null(manifest.Sha256);
        Assert.Null(manifest.Notes);
    }
}

public class UpdatePlannerTests
{
    private static UpdateManifest Manifest(
        string version = "0.2.0",
        UpdateChannel channel = UpdateChannel.Stable,
        string? url = "https://example.com/NexusIsland.zip") =>
        new(version, channel, url, null, null);

    [Fact]
    public void Select_NewerSameChannelWithUrl()
    {
        var manifest = Manifest();

        var selected = UpdatePlanner.Select("0.1.0", UpdateChannel.Stable, manifest);

        Assert.Same(manifest, selected);
    }

    [Fact]
    public void Select_EqualOrOlderReturnsNull()
    {
        Assert.Null(UpdatePlanner.Select("0.2.0", UpdateChannel.Stable, Manifest()));
        Assert.Null(UpdatePlanner.Select("0.3.0", UpdateChannel.Stable, Manifest()));
    }

    [Fact]
    public void Select_ChannelMismatchReturnsNull()
    {
        Assert.Null(UpdatePlanner.Select("0.1.0", UpdateChannel.Stable, Manifest(channel: UpdateChannel.Preview)));
        Assert.Null(UpdatePlanner.Select("0.1.0", UpdateChannel.Dev, Manifest(channel: UpdateChannel.Stable)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Select_BlankUrlReturnsNull(string? url)
    {
        Assert.Null(UpdatePlanner.Select("0.1.0", UpdateChannel.Stable, Manifest(url: url)));
    }

    [Fact]
    public void Select_NullManifestReturnsNull()
    {
        Assert.Null(UpdatePlanner.Select("0.1.0", UpdateChannel.Stable, null));
    }
}
