using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class PageTabsTests
{
    [Fact]
    public void SanitizeHidden_Null_ReturnsEmpty()
    {
        Assert.Empty(PageTabs.SanitizeHidden(null));
    }

    [Fact]
    public void SanitizeHidden_DropsUnknownRequiredAndDuplicates_KeepsNavOrder()
    {
        var result = PageTabs.SanitizeHidden(new[]
        {
            "AiCard", "BogusPage", "AiCard", "SettingsCard", "PageHome", "", "FocusCard",
        });
        Assert.Equal(new[] { "AiCard", "FocusCard" }, result);
    }

    [Fact]
    public void VisiblePages_ExcludesHidden_KeepsRequired()
    {
        var visible = PageTabs.VisiblePages(new[] { "DevCard", "FocusCard" });
        Assert.Equal(
            new[] { "PageHome", "AiCard", "LauncherCard", "ClipboardCard", "NotificationsCard", "SettingsCard", "UpdatesCard" },
            visible);
    }

    [Fact]
    public void VisiblePages_EmptyHidden_ShowsAll()
    {
        Assert.Equal(PageTabs.All, PageTabs.VisiblePages(Array.Empty<string>()));
    }

    [Fact]
    public void WithVisibility_HidingRequired_IsIgnored()
    {
        Assert.Empty(PageTabs.WithVisibility(null, "PageHome", visible: false));
        Assert.Empty(PageTabs.WithVisibility(null, "SettingsCard", visible: false));
    }

    [Fact]
    public void WithVisibility_HideThenShow_RoundTrips()
    {
        var hidden = PageTabs.WithVisibility(null, "AiCard", visible: false);
        Assert.Equal(new[] { "AiCard" }, hidden);
        Assert.False(PageTabs.IsVisible("AiCard", hidden));

        var shown = PageTabs.WithVisibility(hidden, "AiCard", visible: true);
        Assert.Empty(shown);
        Assert.True(PageTabs.IsVisible("AiCard", shown));
    }

    [Fact]
    public void WithVisibility_UnknownPage_IsIgnored()
    {
        Assert.Empty(PageTabs.WithVisibility(null, "Nope", visible: false));
    }

    [Fact]
    public void Settings_Sanitize_FiltersHiddenPageNames()
    {
        var sanitized = new IslandSettings
        {
            HiddenPageNames = new List<string> { "AiCard", "PageHome", "Bogus", "AiCard" },
        }.Sanitized();
        Assert.Equal(new[] { "AiCard" }, sanitized.HiddenPageNames);
    }
}
