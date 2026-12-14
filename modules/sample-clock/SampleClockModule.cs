using Nexus.Core;

namespace Nexus.SampleClock;

/// <summary>
/// Reference isolated module (MOD-1). Runs only inside Nexus.ModuleRunner;
/// demonstrates the IIslandModule lifecycle in a separate process.
/// The runner answers ping with the current time; this module's job is to
/// prove load/init/shutdown isolation (a crash here cannot take down the island).
/// </summary>
public sealed class SampleClockModule : IIslandModule
{
    private DateTimeOffset _startedAt;

    public ModuleManifest Manifest { get; } = new(
        "sample-clock", "Sample Clock", "0.1.0",
        "Reference isolated module: proves out-of-process loading and lifecycle.",
        Array.Empty<string>(),
        new[] { "process.isolated" });

    public void Initialize(IServiceProvider services)
    {
        _startedAt = DateTimeOffset.Now;
        // Services are intentionally null in the isolated runner (no shell access).
        _ = services.GetService(typeof(object));
    }

    public void Shutdown()
    {
        // Release nothing heavy; runner exits right after shutdown-done.
        _ = _startedAt;
    }
}
