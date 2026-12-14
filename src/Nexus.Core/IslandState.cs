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
