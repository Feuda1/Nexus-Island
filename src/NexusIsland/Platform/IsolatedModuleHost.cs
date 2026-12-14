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
        public ModuleJobLimits? Job;

        /// <summary>Set under _gate by the first death reporter (exit event or failed init) so one death schedules exactly one restart.</summary>
        public bool DeathReported;
        public DateTimeOffset StartedAt = DateTimeOffset.UtcNow;
    }

    private readonly List<RunningModule> _running = new();
    private readonly List<IsolatedModuleRecord> _records = new();
    private readonly Dictionary<string, int> _restartAttempts = new();
    private readonly Dictionary<string, CancellationTokenSource> _restartCts = new();
    private readonly Dictionary<string, int> _pingFailures = new();
    private readonly HashSet<string> _starting = new();
    private readonly object _gate = new();
    private Timer? _healthTimer;
    private int _healthTickRunning;
    private bool _stopped;

    /// <summary>MOD-3: auto-restart crashed modules (bounded attempts, backoff). Turning it off cancels pending restarts.</summary>
    public bool AutoRestartEnabled
    {
        get => _autoRestartEnabled;
        set
        {
            _autoRestartEnabled = value;
            if (!value)
            {
                CancelAllPendingRestarts();
            }
        }
    }

    private bool _autoRestartEnabled = true;

    internal const int MaxRestartAttempts = 3;
    private const ulong ProcessMemoryLimitBytes = 512UL * 1024 * 1024;

    /// <summary>Uptime after which a crash no longer counts against the restart budget (Ready alone is not "healthy").</summary>
    private static readonly TimeSpan StabilityWindow = TimeSpan.FromSeconds(60);

    /// <summary>Backoff before restart attempt (0-based): 1s, 3s, then 9s.</summary>
    internal static TimeSpan RestartDelay(int attempt) => attempt switch
    {
        <= 0 => TimeSpan.FromSeconds(1),
        1 => TimeSpan.FromSeconds(3),
        _ => TimeSpan.FromSeconds(9),
    };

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

        EnsureHealthTimerStarted();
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

    /// <summary>Stops one running isolated module (graceful, then kill) and cancels any pending auto-restart.</summary>
    public void StopModule(string moduleId)
    {
        bool hadPendingRestart = CancelPendingRestart(moduleId);
        RunningModule? running;
        lock (_gate)
        {
            running = _running.FirstOrDefault(r => r.Manifest.Id == moduleId);
            if (running is not null) _running.Remove(running); // timed exit is expected, not a crash
        }

        if (running is null)
        {
            if (hadPendingRestart)
            {
                lock (_gate)
                {
                    var existing = _records.FirstOrDefault(r => r.Manifest.Id == moduleId);
                    if (existing is not null)
                    {
                        ReplaceRecord(new IsolatedModuleRecord(existing.Manifest, ModuleStatus.Disabled, null));
                    }
                }
            }

            return;
        }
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
            try { running.Job?.Dispose(); } catch { /* already gone */ }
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

        CancelPendingRestart(moduleId);
        lock (_gate)
        {
            // Claim the start slot atomically: a delayed auto-restart firing at
            // the same moment must not spawn a second runner for this module.
            if (_running.Any(r => r.Manifest.Id == moduleId) || _starting.Contains(moduleId)) return;
            _starting.Add(moduleId);
            _restartAttempts.Remove(moduleId); // manual start = fresh attempt budget
        }

        try
        {
            await StartOneAsync(runner, entry.Manifest, entry.Dir);
        }
        finally
        {
            lock (_gate) { _starting.Remove(moduleId); }
        }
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
        RunningModule? running = null;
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
            running = new RunningModule { Manifest = manifest, Process = process };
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

            running.Job = TryApplyJobLimits(process, manifest.Id);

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
            ReplaceRecord(record); // not AddRecord: a restart must not duplicate the manifest in Records
            FileLogger.Write($"isolated module {manifest.Id} ready (pid {process.Id})");
            ModuleReady?.Invoke(record);
        }
        catch (Exception ex)
        {
            FileLogger.Write($"isolated module {manifest.Id} failed: {ex.Message}");
            try
            {
                // Cleanup BEFORE scheduling: a throwing subscriber must not skip teardown.
                if (registered) KillTree(manifest);
                else
                {
                    process?.Dispose(); // never registered: dispose directly, no leak
                    try { running?.Job?.Dispose(); } catch { /* already gone */ }
                }
            }
            catch { /* already gone */ }

            if (running is not null)
            {
                ReportDeathOnce(running, ex.Message);
            }
            else
            {
                ScheduleRestartOrFail(manifest, ex.Message);
            }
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
        FileLogger.Write($"isolated module {running.Manifest.Id} exited unexpectedly (code {exitCode})");
        try { running.Process.Dispose(); } catch { /* race with StopAll dispose */ }
        try { running.Job?.Dispose(); } catch { /* already gone */ }
        ReportDeathOnce(running, $"process exited (code {exitCode})");
    }

    /// <summary>Outcome of a ping; Superseded means a newer ping replaced this one (not a failure).</summary>
    private enum PingOutcome
    {
        Pong,
        Failed,
        Superseded,
        NotRunning,
    }

    /// <returns>Pong value (module time) or null on timeout/failure/supersede.</returns>
    public async Task<string?> PingAsync(string moduleId, TimeSpan? timeout = null)
    {
        (PingOutcome outcome, string? value) = await PingCoreAsync(moduleId, timeout ?? TimeSpan.FromSeconds(3));
        return outcome == PingOutcome.Pong ? value : null;
    }

    private async Task<(PingOutcome Outcome, string? Value)> PingCoreAsync(string moduleId, TimeSpan timeout)
    {
        RunningModule? running;
        var pong = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            running = _running.FirstOrDefault(r => r.Manifest.Id == moduleId);
            if (running is null) return (PingOutcome.NotRunning, null);
            running.PendingPong?.TrySetResult(SupersededSentinel); // supersede any in-flight ping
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
            return (PingOutcome.Failed, null);
        }

        var winner = await Task.WhenAny(pong.Task, Task.Delay(timeout));
        if (winner != pong.Task)
        {
            lock (_gate)
            {
                // Compare-and-clear: a late pong must not complete a future ping.
                if (ReferenceEquals(running.PendingPong, pong)) running.PendingPong = null;
            }

            return (PingOutcome.Failed, null);
        }

        string? value = await pong.Task;
        return value == SupersededSentinel ? (PingOutcome.Superseded, null) : (PingOutcome.Pong, value);
    }

    private const string SupersededSentinel = "\0superseded";

    public void StopAll()
    {
        lock (_gate)
        {
            _stopped = true; // no schedules/resurrections from here on
            _healthTimer?.Dispose();
            _healthTimer = null;
        }

        List<CancellationTokenSource> pending;
        lock (_gate)
        {
            pending = _restartCts.Values.ToList();
            _restartCts.Clear();
        }

        foreach (var cts in pending)
        {
            try { cts.Cancel(); } catch { /* already cancelled */ }
            try { cts.Dispose(); } catch { /* best effort */ }
        }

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
                try { running.Job?.Dispose(); } catch { /* already gone */ }
            }
        }
    }

    public void Dispose() => StopAll();

    /// <summary>
    /// MOD-3 restart policy: when enabled, a dead module is restarted after a
    /// backoff (1s/3s/9s), at most MaxRestartAttempts times in a row; its record
    /// shows the pending restart instead of a final failure. The ModuleFailed
    /// event (and its UI notification) fires only when the policy is off or the
    /// budget is exhausted. A clean ready resets the budget.
    /// </summary>
    /// <summary>Claims the single death report for this process instance; returns false when already reported.</summary>
    private bool TryClaimDeath(RunningModule running)
    {
        lock (_gate)
        {
            if (running.DeathReported)
            {
                return false;
            }

            running.DeathReported = true;
            return true;
        }
    }

    private void ReportDeathOnce(RunningModule running, string error)
    {
        if (!TryClaimDeath(running))
        {
            return;
        }

        ScheduleRestartOrFail(running.Manifest, error, DateTimeOffset.UtcNow - running.StartedAt);
    }

    private void ScheduleRestartOrFail(IsolatedModuleManifest manifest, string error, TimeSpan? uptime = null)
    {
        lock (_gate)
        {
            if (_stopped)
            {
                // Host is shutting down: record the failure, never resurrect.
                ReplaceRecord(new IsolatedModuleRecord(manifest, ModuleStatus.Failed, error));
                return;
            }

            if (uptime is { } lived && lived >= StabilityWindow && _restartAttempts.ContainsKey(manifest.Id))
            {
                _restartAttempts.Remove(manifest.Id);
                FileLogger.Write($"isolated module {manifest.Id} stayed up {lived.TotalSeconds:0}s; restart budget reset");
            }
        }

        if (!AutoRestartEnabled)
        {
            var failed = new IsolatedModuleRecord(manifest, ModuleStatus.Failed, error);
            ReplaceRecord(failed);
            ModuleFailed?.Invoke(failed);
            return;
        }

        int attempt;
        lock (_gate)
        {
            attempt = (_restartAttempts.TryGetValue(manifest.Id, out int current) ? current : 0) + 1;
            _restartAttempts[manifest.Id] = attempt;
        }

        if (attempt > MaxRestartAttempts)
        {
            lock (_gate) { _restartAttempts.Remove(manifest.Id); }
            var exhausted = new IsolatedModuleRecord(manifest, ModuleStatus.Failed,
                $"{error}; автоперезапуск исчерпан ({MaxRestartAttempts} попыток)");
            ReplaceRecord(exhausted);
            FileLogger.Write($"isolated module {manifest.Id}: auto-restart budget exhausted ({error})");
            ModuleFailed?.Invoke(exhausted);
            return;
        }

        TimeSpan delay = RestartDelay(attempt - 1);
        var pending = new IsolatedModuleRecord(manifest, ModuleStatus.Failed,
            $"{error}; перезапуск {attempt}/{MaxRestartAttempts} через {delay.TotalSeconds:0} с");
        ReplaceRecord(pending);
        FileLogger.Write($"isolated module {manifest.Id} will restart in {delay.TotalSeconds:0}s (attempt {attempt}/{MaxRestartAttempts})");

        var cts = new CancellationTokenSource();
        lock (_gate)
        {
            if (_restartCts.TryGetValue(manifest.Id, out var previous))
            {
                try { previous.Cancel(); } catch { /* superseded */ }
                try { previous.Dispose(); } catch { /* best effort */ }
            }

            _restartCts[manifest.Id] = cts;
        }

        _ = RestartAfterDelayAsync(manifest, delay, cts);
    }

    private async Task RestartAfterDelayAsync(
        IsolatedModuleManifest manifest, TimeSpan delay, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(delay, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return; // stopped manually or host shutting down
        }

        // Claim the start slot atomically (see StartModuleAsync): if a manual
        // start, another restart, or StopAll beat us to it, stand down.
        lock (_gate)
        {
            if (_restartCts.TryGetValue(manifest.Id, out var current) && ReferenceEquals(current, cts))
            {
                _restartCts.Remove(manifest.Id);
            }

            if (_stopped || !AutoRestartEnabled
                || _running.Any(r => r.Manifest.Id == manifest.Id)
                || _starting.Contains(manifest.Id))
            {
                try { cts.Dispose(); } catch { /* a concurrent cancel may own it */ }
                return;
            }

            _starting.Add(manifest.Id);
        }

        try
        {
            var entry = Discovered.FirstOrDefault(d => d.Manifest.Id == manifest.Id);
            if (entry.Manifest is null)
            {
                return;
            }

            string? runner = ResolveRunnerExe();
            if (runner is null)
            {
                return;
            }

            await StartOneAsync(runner, entry.Manifest, entry.Dir);
        }
        finally
        {
            lock (_gate) { _starting.Remove(manifest.Id); }
            try { cts.Dispose(); } catch { /* raced with CancelPendingRestart */ }
        }
    }

    /// <summary>Cancels every pending auto-restart and rewrites those records to plain failures.</summary>
    private void CancelAllPendingRestarts()
    {
        List<KeyValuePair<string, CancellationTokenSource>> pending;
        lock (_gate)
        {
            pending = _restartCts.ToList();
            _restartCts.Clear();
        }

        foreach ((string id, CancellationTokenSource cts) in pending)
        {
            try { cts.Cancel(); } catch { /* already cancelled */ }
            try { cts.Dispose(); } catch { /* best effort */ }
            lock (_gate)
            {
                var existing = _records.FirstOrDefault(r => r.Manifest.Id == id);
                if (existing is not null)
                {
                    ReplaceRecord(new IsolatedModuleRecord(existing.Manifest, ModuleStatus.Failed,
                        "автоперезапуск отключён"));
                }
            }
        }
    }

    /// <returns>True when a pending auto-restart was actually cancelled.</returns>
    private bool CancelPendingRestart(string moduleId)
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (!_restartCts.TryGetValue(moduleId, out cts))
            {
                return false;
            }

            _restartCts.Remove(moduleId);
        }

        try { cts.Cancel(); } catch { /* already cancelled */ }
        try { cts.Dispose(); } catch { /* best effort */ }
        return true;
    }

    private void EnsureHealthTimerStarted()
    {
        lock (_gate)
        {
            _healthTimer ??= new Timer(static state => { if (state is IsolatedModuleHost host) _ = host.HealthTickAsync(); },
                this, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        }
    }

    /// <summary>
    /// Periodic ping: a module must miss TWO consecutive pings before it is
    /// terminated (a single 3s delay under load is not death); the exit path
    /// then applies the restart policy. Superseded pings never count as misses.
    /// </summary>
    private async Task HealthTickAsync()
    {
        if (Interlocked.CompareExchange(ref _healthTickRunning, 1, 0) != 0)
        {
            return; // previous tick still running: never overlap
        }

        try
        {
            List<string> ids;
            lock (_gate) { ids = _running.Select(r => r.Manifest.Id).ToList(); }
            foreach (string id in ids)
            {
                (PingOutcome outcome, _) = await PingCoreAsync(id, TimeSpan.FromSeconds(3));
                switch (outcome)
                {
                    case PingOutcome.Pong:
                        lock (_gate) { _pingFailures.Remove(id); }
                        continue;
                    case PingOutcome.Superseded:
                    case PingOutcome.NotRunning:
                        continue; // not evidence of death
                }

                int failures;
                lock (_gate)
                {
                    failures = (_pingFailures.TryGetValue(id, out int f) ? f : 0) + 1;
                    _pingFailures[id] = failures;
                }

                if (failures < 2)
                {
                    FileLogger.Write($"isolated[{id}] health ping missed ({failures}/2)");
                    continue;
                }

                RunningModule? running;
                lock (_gate) { running = _running.FirstOrDefault(r => r.Manifest.Id == id); }
                if (running is null)
                {
                    continue; // exited meanwhile: HandleExit owns it
                }

                FileLogger.Write($"isolated[{id}] health ping failed twice; terminating");
                try
                {
                    if (!running.Process.HasExited)
                    {
                        running.Process.Kill(entireProcessTree: true);
                    }
                }
                catch { /* raced with HandleExit */ }
                // The Exited event drives ScheduleRestartOrFail.
            }
        }
        finally
        {
            Interlocked.Exchange(ref _healthTickRunning, 0);
        }
    }

    private static ModuleJobLimits? TryApplyJobLimits(Process process, string moduleId)
    {
        ModuleJobLimits? job = null;
        try
        {
            job = new ModuleJobLimits(ProcessMemoryLimitBytes);
            job.Assign(process);
            FileLogger.Write($"isolated[{moduleId}] job limits applied (process memory {ProcessMemoryLimitBytes / (1024 * 1024)} MB)");
            return job;
        }
        catch (Exception ex)
        {
            // Assign can fail after a successful create (process already exited,
            // nested-job restrictions): never leak the job handle.
            try { job?.Dispose(); } catch { /* best effort */ }
            FileLogger.Write($"isolated[{moduleId}] job limits not applied: {ex.Message}");
            return null;
        }
    }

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

            try { running.Job?.Dispose(); } catch { /* already gone */ }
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
