using System.Diagnostics;
using System.IO;
using System.Text;
using Nexus.Core;

namespace NexusIsland.Platform;

/// <summary>Status of an isolated (out-of-process) module.</summary>
internal sealed record IsolatedModuleRecord(IsolatedModuleManifest Manifest, ModuleStatus Status, string? LastError);

/// <summary>
/// Hosts modules in separate Nexus.ModuleRunner processes (MOD-1).
/// Discovery: %APPDATA%\NexusIsland\modules\*\manifest.json (id/name/version/dll/entryType).
/// A crashed child only marks its record Failed — the island keeps running.
/// Communication is JSON Lines over stdin/stdout (Nexus.Core.ModuleProtocol).
/// </summary>
internal sealed class IsolatedModuleHost : IDisposable
{
    private sealed class RunningModule
    {
        public required IsolatedModuleManifest Manifest { get; init; }
        public required Process Process { get; init; }
        public TaskCompletionSource<string?>? PendingPong;
        public TaskCompletionSource<bool>? PendingReady;
    }

    private readonly List<RunningModule> _running = new();
    private readonly List<IsolatedModuleRecord> _records = new();
    private readonly object _gate = new();

    /// <summary>Raised (threadpool) when an isolated module finished init.</summary>
    public event Action<IsolatedModuleRecord>? ModuleReady;

    /// <summary>Raised (threadpool) when an isolated module failed/crashed.</summary>
    public event Action<IsolatedModuleRecord>? ModuleFailed;

    public IReadOnlyList<IsolatedModuleRecord> Records
    {
        get { lock (_gate) { return _records.ToList(); } }
    }

    private static string ModulesRoot => Path.Combine(AppPaths.Root, "modules");

    public static IReadOnlyList<(IsolatedModuleManifest Manifest, string Dir)> Discover()
    {
        var result = new List<(IsolatedModuleManifest, string)>();
        try
        {
            if (!Directory.Exists(ModulesRoot)) return result;
            foreach (string dir in Directory.EnumerateDirectories(ModulesRoot))
            {
                string manifestPath = Path.Combine(dir, "manifest.json");
                if (!File.Exists(manifestPath)) continue;
                var manifest = IsolatedModuleManifestJson.TryParse(File.ReadAllText(manifestPath));
                if (manifest is null)
                {
                    FileLogger.Write($"isolated module manifest invalid: {manifestPath}");
                    continue;
                }

                // Sanitize: manifest comes from a user-writable folder; never let
                // Dll escape the module directory ("../../evil.dll").
                string dllName = Path.GetFileName(manifest.Dll);
                if (!string.Equals(dllName, manifest.Dll, StringComparison.OrdinalIgnoreCase))
                {
                    FileLogger.Write($"isolated module '{manifest.Id}': dll path not allowed ({manifest.Dll})");
                    continue;
                }

                if (!File.Exists(Path.Combine(dir, dllName)))
                {
                    FileLogger.Write($"isolated module '{manifest.Id}': dll missing ({dllName})");
                    continue;
                }

                result.Add((manifest with { Dll = dllName }, dir));
            }
        }
        catch (Exception ex)
        {
            FileLogger.Write($"isolated module discovery failed: {ex.Message}");
        }

        return result;
    }

    private static string? ResolveRunnerExe()
    {
        string beside = Path.Combine(AppContext.BaseDirectory, "Nexus.ModuleRunner.exe");
        if (File.Exists(beside)) return beside;

        // Dev layout: island bin -> up to src/ -> Nexus.ModuleRunner build output.
        string devPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..",
            "Nexus.ModuleRunner", "bin", "Release", "net8.0", "Nexus.ModuleRunner.exe"));
        return File.Exists(devPath) ? devPath : null;
    }

    private List<(IsolatedModuleManifest Manifest, string Dir)>? _discoveredCache;

    /// <summary>Discovered modules (cached; refreshed on <see cref="StartAllAsync"/>).</summary>
    public IReadOnlyList<(IsolatedModuleManifest Manifest, string Dir)> Discovered =>
        _discoveredCache ?? Discover().ToList();

    public async Task StartAllAsync(IReadOnlyCollection<string>? disabledIds = null)
    {
        string? runner = ResolveRunnerExe();
        var discovered = Discover().ToList();
        _discoveredCache = discovered;
        if (discovered.Count == 0) return;

        if (runner is null)
        {
            FileLogger.Write("isolated modules: Nexus.ModuleRunner.exe not found (build src/Nexus.ModuleRunner)");
            foreach (var (manifest, _) in discovered)
            {
                AddRecord(new IsolatedModuleRecord(manifest, ModuleStatus.Failed, "runner not found"));
            }

            return;
        }

        foreach (var (manifest, dir) in discovered)
        {
            if (disabledIds is not null && disabledIds.Contains(manifest.Id))
            {
                AddRecord(new IsolatedModuleRecord(manifest, ModuleStatus.Disabled, null));
                continue;
            }

            await StartOneAsync(runner, manifest, dir);
        }
    }

    /// <summary>Stops one running isolated module (graceful, then kill). No-op if not running.</summary>
    public void StopModule(string moduleId)
    {
        RunningModule? running;
        lock (_gate)
        {
            running = _running.FirstOrDefault(r => r.Manifest.Id == moduleId);
            if (running is not null) _running.Remove(running); // timed exit is expected, not a crash
        }

        if (running is null) return;
        try
        {
            if (!running.Process.HasExited)
            {
                SendSync(running.Process, new ModuleMessage { Cmd = ModuleProtocol.CmdShutdown, Id = moduleId });
                if (!running.Process.WaitForExit(1000))
                {
                    running.Process.Kill(entireProcessTree: true);
                }
            }
        }
        catch { /* already gone */ }
        finally
        {
            try { running.Process.Dispose(); } catch { /* raced with HandleExit */ }
        }

        ReplaceRecord(new IsolatedModuleRecord(running.Manifest, ModuleStatus.Disabled, null));
    }

    /// <summary>Starts (or restarts) one discovered module.</summary>
    public async Task StartModuleAsync(string moduleId)
    {
        string? runner = ResolveRunnerExe();
        var discovered = Discovered;
        var entry = discovered.FirstOrDefault(d => d.Manifest.Id == moduleId);
        if (entry.Manifest is null)
        {
            FileLogger.Write($"isolated module '{moduleId}' not discovered");
            return;
        }

        if (runner is null)
        {
            ReplaceRecord(new IsolatedModuleRecord(entry.Manifest, ModuleStatus.Failed, "runner not found"));
            return;
        }

        lock (_gate)
        {
            if (_running.Any(r => r.Manifest.Id == moduleId)) return; // already running
        }

        await StartOneAsync(runner, entry.Manifest, entry.Dir);
    }

    /// <summary>Restart = stop (if running) + start.</summary>
    public async Task RestartModuleAsync(string moduleId)
    {
        StopModule(moduleId);
        await StartModuleAsync(moduleId);
    }

    private async Task StartOneAsync(string runnerExe, IsolatedModuleManifest manifest, string dir)
    {
        Process? process = null;
        bool registered = false;
        try
        {
            var startInfo = new ProcessStartInfo(runnerExe)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                ArgumentList = { dir, manifest.Dll, manifest.EntryType },
            };

            process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            var running = new RunningModule { Manifest = manifest, Process = process };
            process.OutputDataReceived += (_, e) => HandleOutput(running, e.Data);
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    FileLogger.Write($"isolated[{manifest.Id}] stderr: {e.Data}");
                }
            };
            process.Exited += (_, _) => HandleExit(running);

            if (!process.Start())
            {
                throw new InvalidOperationException("process.Start returned false");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            lock (_gate) { _running.Add(running); }
            registered = true;

            var readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate) { running.PendingReady = readyTcs; }
            if (!await SendAsync(process, new ModuleMessage { Cmd = ModuleProtocol.CmdInit, Id = manifest.Id }))
            {
                throw new InvalidOperationException("child stdin broken before init");
            }
            bool ready = await Task.WhenAny(readyTcs.Task, Task.Delay(TimeSpan.FromSeconds(5))) == readyTcs.Task
                         && await readyTcs.Task;

            if (!ready)
            {
                throw new InvalidOperationException("no ready event within 5s");
            }

            var record = new IsolatedModuleRecord(manifest, ModuleStatus.Running, null);
            AddRecord(record);
            FileLogger.Write($"isolated module {manifest.Id} ready (pid {process.Id})");
            ModuleReady?.Invoke(record);
        }
        catch (Exception ex)
        {
            var record = new IsolatedModuleRecord(manifest, ModuleStatus.Failed, ex.Message);
            ReplaceRecord(record);
            FileLogger.Write($"isolated module {manifest.Id} failed: {ex.Message}");
            try
            {
                // Cleanup BEFORE raising: a throwing subscriber must not skip teardown.
                if (registered) KillTree(manifest);
                else process?.Dispose(); // never registered: dispose directly, no leak
            }
            catch { /* already gone */ }

            ModuleFailed?.Invoke(record);
        }
    }

    private void HandleOutput(RunningModule running, string? line)
    {
        var msg = ModuleMessageJson.TryDeserialize(line);
        if (msg is null) return;

        switch (msg.Event)
        {
            case ModuleProtocol.EventReady:
                lock (_gate) { running.PendingReady?.TrySetResult(true); }
                break;
            case ModuleProtocol.EventPong:
                lock (_gate) { running.PendingPong?.TrySetResult(msg.Value); }
                break;
            case ModuleProtocol.EventError:
                FileLogger.Write($"isolated[{running.Manifest.Id}] error: {msg.Message}");
                lock (_gate) { running.PendingReady?.TrySetResult(false); }
                break;
            case ModuleProtocol.EventShutdownDone:
                break;
        }
    }

    private void HandleExit(RunningModule running)
    {
        bool wasRunning;
        lock (_gate)
        {
            wasRunning = _running.Remove(running);
            running.PendingReady?.TrySetResult(false);
            running.PendingPong?.TrySetResult(null);
        }

        if (!wasRunning) return; // intentional stop already handled
        int SafeExitCode()
        {
            try { return running.Process.ExitCode; }
            catch { return -1; } // disposed process (shutdown race): never throw on threadpool
        }

        int exitCode = SafeExitCode();
        var record = new IsolatedModuleRecord(
            running.Manifest, ModuleStatus.Failed, $"process exited (code {exitCode})");
        ReplaceRecord(record);
        FileLogger.Write($"isolated module {running.Manifest.Id} exited unexpectedly (code {exitCode})");
        try { running.Process.Dispose(); } catch { /* race with StopAll dispose */ }
        ModuleFailed?.Invoke(record);
    }

    /// <returns>Pong value (module time) or null on timeout/failure.</returns>
    public async Task<string?> PingAsync(string moduleId, TimeSpan? timeout = null)
    {
        RunningModule? running;
        var pong = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            running = _running.FirstOrDefault(r => r.Manifest.Id == moduleId);
            if (running is null) return null;
            running.PendingPong?.TrySetResult(null); // supersede any in-flight ping
            running.PendingPong = pong;
        }

        bool sent = await SendAsync(running.Process, new ModuleMessage { Cmd = ModuleProtocol.CmdPing, Id = moduleId });
        if (!sent)
        {
            lock (_gate)
            {
                if (ReferenceEquals(running.PendingPong, pong)) running.PendingPong = null;
            }

            FileLogger.Write($"isolated[{moduleId}] ping send failed (child gone)");
            return null;
        }

        var winner = await Task.WhenAny(pong.Task, Task.Delay(timeout ?? TimeSpan.FromSeconds(3)));
        if (winner != pong.Task)
        {
            lock (_gate)
            {
                // Compare-and-clear: a late pong must not complete a future ping.
                if (ReferenceEquals(running.PendingPong, pong)) running.PendingPong = null;
            }

            return null;
        }

        return await pong.Task;
    }

    public void StopAll()
    {
        List<RunningModule> snapshot;
        lock (_gate)
        {
            snapshot = _running.ToList();
            _running.Clear(); // exits after this are expected, not failures
        }

        foreach (var running in snapshot)
        {
            try
            {
                if (!running.Process.HasExited)
                {
                    SendSync(running.Process, new ModuleMessage { Cmd = ModuleProtocol.CmdShutdown, Id = running.Manifest.Id });
                    if (!running.Process.WaitForExit(1000))
                    {
                        running.Process.Kill(entireProcessTree: true);
                    }
                }
            }
            catch { /* best effort on shutdown */ }
            finally
            {
                running.Process.Dispose();
            }
        }
    }

    public void Dispose() => StopAll();

    private void KillTree(IsolatedModuleManifest manifest)
    {
        lock (_gate)
        {
            var running = _running.FirstOrDefault(r => r.Manifest.Id == manifest.Id);
            if (running is null) return;
            _running.Remove(running);
            try
            {
                if (!running.Process.HasExited) running.Process.Kill(entireProcessTree: true);
                running.Process.Dispose();
            }
            catch { /* already gone */ }
        }
    }

    private void AddRecord(IsolatedModuleRecord record)
    {
        lock (_gate) { _records.Add(record); }
    }

    private void ReplaceRecord(IsolatedModuleRecord record)
    {
        lock (_gate)
        {
            _records.RemoveAll(r => r.Manifest.Id == record.Manifest.Id);
            _records.Add(record);
        }
    }

    /// <returns>false when the child is gone/broken pipe (TOCTOU-safe).</returns>
    private static async Task<bool> SendAsync(Process process, ModuleMessage message)
    {
        try
        {
            if (process.HasExited) return false;
            await process.StandardInput.WriteLineAsync(ModuleMessageJson.Serialize(message));
            await process.StandardInput.FlushAsync();
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
    }

    private static void SendSync(Process process, ModuleMessage message)
    {
        process.StandardInput.WriteLine(ModuleMessageJson.Serialize(message));
        process.StandardInput.Flush();
    }
}
