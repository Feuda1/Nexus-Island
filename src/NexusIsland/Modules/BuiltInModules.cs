using Nexus.Core;
using NexusIsland.Platform;

namespace NexusIsland.Modules;

/// <summary>
/// Built-in module adapters. Thin wrappers that give each feature a manifest,
/// lifecycle and permission list so the registry can isolate failures per module
/// (see ARCHITECTURE.md). The heavy lifting lives in Platform services.
/// </summary>
internal sealed class SystemModule : IIslandModule
{
    public SystemMonitor Monitor { get; } = new();

    public ModuleManifest Manifest { get; } = new(
        "nexus.system", "System Monitor", "0.1.0",
        "CPU, memory, drives, battery and network indicators.",
        Array.Empty<string>(),
        new[] { "performance-counters.read" });

    public void Initialize(IServiceProvider services) { }
    public void Shutdown() => Monitor.Dispose();
}

internal sealed class MediaModule : IIslandModule
{
    public MediaService Service { get; } = new();

    public ModuleManifest Manifest { get; } = new(
        "nexus.media", "Media Center", "0.1.0",
        "Windows media sessions (SMTC): now playing, transport, artwork.",
        Array.Empty<string>(),
        new[] { "media.transport-control" });

    public async void Initialize(IServiceProvider services)
    {
        await Service.InitializeAsync();
    }

    public void Shutdown() => Service.Dispose();
}

internal sealed class ClipboardModule : IIslandModule
{
    public ClipboardHistory History { get; } = new();
    public SqliteStorage Storage { get; } = new();

    public ModuleManifest Manifest { get; } = new(
        "nexus.clipboard", "Clipboard Manager", "0.1.0",
        "Bounded text clipboard history with pinning and retention (SQLite).",
        Array.Empty<string>(),
        new[] { "clipboard.read.own-process", "storage.sqlite" });

    public void Initialize(IServiceProvider services)
    {
        History.Restore(Storage.LoadClipboard());
    }

    /// <summary>Persists current history incrementally (upsert by Id).</summary>
    public bool Save() => Storage.UpsertClipboard(History.Entries);

    // MainWindow saves explicitly during shutdown; nothing to flush here.
    public void Shutdown() { }
}

internal sealed class LauncherModule : IIslandModule
{
    public LauncherService Service { get; } = new();

    public ModuleManifest Manifest { get; } = new(
        "nexus.launcher", "Application Launcher", "0.1.0",
        "Search and launch Start-menu apps and PATH executables.",
        Array.Empty<string>(),
        new[] { "process.launch.user-initiated" });

    public void Initialize(IServiceProvider services) { }
    public void Shutdown() { }
}

internal sealed class NotificationsModule : IIslandModule
{
    public List<IslandNotification> Items { get; } = new();

    /// <summary>NOTIF-7: removes one occurrence. IslandNotification is a
    /// record, so removal is by VALUE equality (first equal copy goes) —
    /// indistinguishable for the user and for the DB triple match. False
    /// when already gone (cap-trimmed concurrently); benign.</summary>
    public bool Remove(IslandNotification item) => Items.Remove(item);

    public ModuleManifest Manifest { get; } = new(
        "nexus.notifications", "Notification Center", "0.1.0",
        "Internal Nexus notifications with history and Do Not Disturb.",
        Array.Empty<string>(),
        Array.Empty<string>());

    public void Initialize(IServiceProvider services) { }
    public void Shutdown() { }
}
