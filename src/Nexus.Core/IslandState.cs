namespace Nexus.Core;

/// <summary>Visual states of the island. Transitions are animated by the shell.</summary>
public enum IslandState
{
    Hidden,
    Idle,
    Hover,
    Expanded,
    Notification,
    Focus,
}

public enum IslandTheme
{
    Auto,
    Dark,
    Light,
}

public enum ModuleStatus
{
    Registered,
    Running,
    Failed,
    Disabled,
}

/// <summary>Priority bucket for a notification (Notification Center).</summary>
public enum NotificationPriority
{
    Low,
    Normal,
    High,
}

/// <summary>
/// Notification-center display filter (NOTIF-5). Session-only UI state —
/// deliberately not persisted: the center always opens on "all".
/// <see cref="Important"/> keeps Normal and High, dropping the Low stream
/// (module heartbeats, pomodoro ticks, gaming summaries) that buries the
/// entries the user actually needs. Clearing stays global regardless of
/// filter: the filter is a view, never a deletion scope.
/// </summary>
public enum NotificationFilterKind
{
    All,
    Important,
}

public static class NotificationFilter
{
    public static bool Matches(NotificationPriority priority, NotificationFilterKind filter) =>
        filter == NotificationFilterKind.All || priority >= NotificationPriority.Normal;

    public static IReadOnlyList<IslandNotification> Apply(
        IReadOnlyList<IslandNotification> items, NotificationFilterKind filter) =>
        filter == NotificationFilterKind.All
            ? items
            : items.Where(i => Matches(i.Priority, filter)).ToList();
}
