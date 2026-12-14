using System.Reflection;
using System.Runtime.Loader;
using Nexus.Core;

// Nexus.ModuleRunner — isolated module process (MOD-1).
// Usage: Nexus.ModuleRunner <moduleDir> <dllFileName> <entryTypeFullName>
// Protocol: JSON Lines via stdin/stdout (see Nexus.Core.ModuleProtocol).
// The module runs in its own process: if it crashes or hangs, the island
// shell only sees a dead/exited child and marks the module Failed.

if (args.Length < 3)
{
    Write(new ModuleMessage { Event = ModuleProtocol.EventError, Message = "usage: Nexus.ModuleRunner <dir> <dll> <entryType>" });
    return 2;
}

string moduleDir = args[0];
string dllPath = Path.Combine(moduleDir, args[1]);
string entryType = args[2];

IIslandModule? module = null;

string? line;
while ((line = Console.In.ReadLine()) is not null)
{
    var msg = ModuleMessageJson.TryDeserialize(line);
    if (msg?.Cmd is null) continue;

    switch (msg.Cmd)
    {
        case ModuleProtocol.CmdInit:
            try
            {
                module = LoadModule(moduleDir, dllPath, entryType);
                module.Initialize(NullServices.Instance);
                Write(new ModuleMessage
                {
                    Event = ModuleProtocol.EventReady,
                    Id = module.Manifest.Id,
                    Value = module.Manifest.Version,
                });
            }
            catch (Exception ex)
            {
                Write(new ModuleMessage { Event = ModuleProtocol.EventError, Message = ex.Message });
            }

            break;

        case ModuleProtocol.CmdPing:
            Write(new ModuleMessage
            {
                Event = ModuleProtocol.EventPong,
                Id = module?.Manifest.Id,
                Value = module is null ? "not-initialized" : DateTimeOffset.Now.ToString("HH:mm:ss"),
            });
            break;

        case ModuleProtocol.CmdShutdown:
            try { module?.Shutdown(); } catch { /* best effort */ }
            Write(new ModuleMessage { Event = ModuleProtocol.EventShutdownDone, Id = module?.Manifest.Id });
            return 0;
    }
}

return 0; // stdin closed by host

static IIslandModule LoadModule(string dir, string dllPath, string entryType)
{
    var context = new AssemblyLoadContext("NexusIsolatedModule", isCollectible: false);
    context.Resolving += (_, name) =>
    {
        // Resolve Nexus.Core and framework deps from the runner's own context first.
        if (name.Name == typeof(IIslandModule).Assembly.GetName().Name)
        {
            return typeof(IIslandModule).Assembly;
        }

        string candidate = Path.Combine(dir, name.Name + ".dll");
        return File.Exists(candidate) ? context.LoadFromAssemblyPath(candidate) : null;
    };

    var assembly = context.LoadFromAssemblyPath(dllPath);
    var type = assembly.GetType(entryType)
        ?? throw new InvalidOperationException($"entry type '{entryType}' not found in {dllPath}");
    if (Activator.CreateInstance(type) is not IIslandModule instance)
    {
        throw new InvalidOperationException($"entry type '{entryType}' does not implement IIslandModule");
    }

    return instance;
}

static void Write(ModuleMessage message)
{
    Console.Out.WriteLine(ModuleMessageJson.Serialize(message));
    Console.Out.Flush();
}

sealed class NullServices : IServiceProvider
{
    public static readonly NullServices Instance = new();
    public object? GetService(Type serviceType) => null;
}
