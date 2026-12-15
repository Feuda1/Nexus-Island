namespace Nexus.Core;

/// <summary>
/// Page-tab catalog and visibility rules for the expanded panel (CUST-2).
/// The shell keeps the XAML page elements and nav buttons; this pure logic
/// decides which tabs exist so the rule is unit-testable: unknown names are
/// dropped, duplicates collapse, and the required tabs (Home + Settings)
/// can never be hidden — the user must always be able to get back.
/// </summary>
public static class PageTabs
{
    /// <summary>All sub-island pages, in nav order. Mirrors the shell's
    /// PageNames / tab Tags — keep the two lists in sync.</summary>
    public static readonly string[] All =
    {
        "PageHome", "DevCard", "AiCard", "LauncherCard",
        "ClipboardCard", "NotificationsCard", "SettingsCard", "UpdatesCard", "FocusCard",
    };

    /// <summary>Pages that must stay reachable no matter the user setting:
    /// Home (the island's face) and Settings (where this very setting lives).</summary>
    public static readonly string[] Required = { "PageHome", "SettingsCard" };

    /// <summary>Sanitizes a persisted hidden-list: keeps only known,
    /// non-required page names, de-duplicated, in canonical nav order.</summary>
    public static List<string> SanitizeHidden(IEnumerable<string>? hidden)
    {
        if (hidden is null)
        {
            return new List<string>();
        }

        var wanted = new HashSet<string>(hidden.Where(h => !string.IsNullOrWhiteSpace(h)), StringComparer.Ordinal);
        var result = new List<string>();
        foreach (string page in All)
        {
            if (wanted.Contains(page) && !Required.Contains(page))
            {
                result.Add(page);
            }
        }

        return result;
    }

    /// <summary>Pages whose tabs should be shown, in nav order.</summary>
    public static List<string> VisiblePages(IEnumerable<string>? hidden)
    {
        var hiddenSet = new HashSet<string>(SanitizeHidden(hidden), StringComparer.Ordinal);
        return All.Where(page => !hiddenSet.Contains(page)).ToList();
    }

    /// <summary>True when the given page's tab must be shown.</summary>
    public static bool IsVisible(string page, IEnumerable<string>? hidden)
        => VisiblePages(hidden).Contains(page);

    /// <summary>Applies a show/hide toggle to a hidden-list and returns the
    /// sanitized result. Required pages ignore hide requests.</summary>
    public static List<string> WithVisibility(IEnumerable<string>? hidden, string page, bool visible)
    {
        List<string> result = SanitizeHidden(hidden);
        if (!All.Contains(page) || Required.Contains(page))
        {
            return result;
        }

        if (visible)
        {
            result.Remove(page);
        }
        else if (!result.Contains(page))
        {
            result.Add(page);
        }

        return SanitizeHidden(result);
    }
}
