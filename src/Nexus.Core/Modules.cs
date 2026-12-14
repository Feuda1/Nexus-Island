namespace Nexus.Core;

/// <summary>
/// Stable contract between the shell and an island module.
/// A module must never crash the shell: <see cref="ModuleRegistry"/> isolates faults.
/// </summary>
public interface IIslandModule
{
    ModuleManifest Manifest { get; }

    /// <summary>Called once when the module is enabled. Throwing marks it Failed.</summary>
    void Initialize(IServiceProvider services);

    /// <summary>Called on shutdown / disable. Must release timers and subscriptions.</summary>
    void Shutdown();
}

/// <summary>Self-description of a module (shown in the registry / marketplace).</summary>
public sealed record ModuleManifest(
    string Id,
    string Name,
    string Version,
    string Description,
    IReadOnlyList<string> Dependencies,
    IReadOnlyList<string> Permissions);

public sealed record ModuleRecord(ModuleManifest Manifest, ModuleStatus Status, string? LastError);

/// <summary>
/// Registry of in-process modules with fault isolation.
/// One throwing module becomes <see cref="ModuleStatus.Failed"/>; the rest keep running.
/// Isolated out-of-process modules arrive in a later iteration (see ROADMAP).
/// </summary>
public sealed class ModuleRegistry
{
    private readonly Dictionary<string, (IIslandModule Module, ModuleRecord Record)> _modules = new();

    public IReadOnlyCollection<ModuleRecord> Modules =>
        _modules.Values.Select(v => v.Record).ToList();

    public bool Register(IIslandModule module, IServiceProvider? services = null)
    {
        ArgumentNullException.ThrowIfNull(module);
        string id = module.Manifest.Id;
        if (_modules.ContainsKey(id))
        {
            return false;
        }

        var record = new ModuleRecord(module.Manifest, ModuleStatus.Registered, null);
        _modules[id] = (module, record);

        try
        {
            module.Initialize(services ?? EmptyServices.Instance);
            record = record with { Status = ModuleStatus.Running };
        }
        catch (Exception ex)
        {
            record = record with { Status = ModuleStatus.Failed, LastError = ex.Message };
        }

        _modules[id] = (module, record);
        return record.Status == ModuleStatus.Running;
    }

    public bool Disable(string id)
    {
        if (!_modules.TryGetValue(id, out var entry))
        {
            return false;
        }

        try
        {
            entry.Module.Shutdown();
        }
        catch
        {
            // A module that fails to shut down cleanly is still marked disabled.
        }

        _modules[id] = (entry.Module, entry.Record with { Status = ModuleStatus.Disabled });
        return true;
    }

    public void ShutdownAll()
    {
        foreach (var (id, entry) in _modules.ToList())
        {
            if (entry.Record.Status == ModuleStatus.Running)
            {
                Disable(id);
            }
        }
    }

    private sealed class EmptyServices : IServiceProvider
    {
        public static readonly EmptyServices Instance = new();
        public object? GetService(Type serviceType) => null;
    }
}

/// <summary>A notification produced by any module, shown by the Notification Center.</summary>
public sealed record IslandNotification(
    string Title,
    string Body,
    NotificationPriority Priority = NotificationPriority.Normal,
    DateTimeOffset? At = null)
{
    public DateTimeOffset Timestamp { get; init; } = At ?? DateTimeOffset.Now;
}
