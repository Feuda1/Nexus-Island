using System.Globalization;

namespace Nexus.Core;

/// <summary>
/// Unread-notification badge text for the page tab (NOTIF-4): empty for
/// zero/negative counts (nothing unread — the tab label stands alone),
/// the plain number up to 99, "99+" above that so the tab never grows
/// past three glyphs.
/// </summary>
public static class NotificationBadge
{
    public static string Format(long unread) =>
        unread <= 0
            ? string.Empty
            : unread > 99
                ? "99+"
                : unread.ToString(CultureInfo.InvariantCulture);
}
