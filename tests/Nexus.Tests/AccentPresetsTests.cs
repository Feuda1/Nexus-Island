using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class AccentPresetsTests
{
    [Fact]
    public void All_HasSixWithUniqueIdsAndValidHex()
    {
        Assert.Equal(6, AccentPresets.All.Count);
        Assert.Equal(6, AccentPresets.All.Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (AccentPreset preset in AccentPresets.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(preset.Name));
            Assert.StartsWith("#FF", preset.ArgbHex, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(9, preset.ArgbHex.Length); // #AARRGGBB
            Assert.True(preset.ArgbHex.Skip(1).All(Uri.IsHexDigit), preset.ArgbHex);
        }
    }

    [Fact]
    public void Default_IsDesignSystemBlue()
    {
        AccentPreset def = AccentPresets.ById(AccentPresets.DefaultId);
        Assert.Equal("default", def.Id);
        Assert.Equal("#FF5E9BFF", def.ArgbHex);
    }

    [Theory]
    [InlineData("VIOLET", "violet")]
    [InlineData("Teal", "teal")]
    public void ById_IsCaseInsensitive(string input, string expectedId)
    {
        Assert.Equal(expectedId, AccentPresets.ById(input).Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("no-such-accent")]
    public void ById_UnknownFallsBackToDefault(string? input)
    {
        Assert.Equal(AccentPresets.DefaultId, AccentPresets.ById(input).Id);
    }

    [Fact]
    public void SettingsSanitize_NormalizesAccentPreset()
    {
        var unknown = new IslandSettings { AccentPresetId = "nope" }.Sanitized();
        Assert.Equal(AccentPresets.DefaultId, unknown.AccentPresetId);

        var known = new IslandSettings { AccentPresetId = "ROSE" }.Sanitized();
        Assert.Equal("rose", known.AccentPresetId);
    }
}
