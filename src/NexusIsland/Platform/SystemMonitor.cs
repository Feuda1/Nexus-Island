using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Nexus.Core;

namespace NexusIsland.Platform;

/// <summary>
/// Samples CPU / RAM / drives / battery / network using Win32 + BCL only.
/// Each source degrades gracefully: a counter that cannot be read reports "unknown"
/// (null) instead of fake data. Call <see cref="Sample"/> on a pooled timer —
/// the shell pauses sampling while the island is hidden.
/// </summary>
internal sealed class SystemMonitor : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint LowDateTime;
        public uint HighDateTime;
        public ulong ToUlong() => ((ulong)HighDateTime << 32) | LowDateTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private sealed class MEMORYSTATUSEX
    {
        public uint cb = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
        public uint dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

    // SYS-3: monotonic milliseconds since boot (wraps at ~584M years).
    [DllImport("kernel32.dll")]
    private static extern ulong GetTickCount64();

    // SYS-4: battery estimate. Layout mirrors winbase.h SYSTEM_POWER_STATUS.
    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte Reserved1;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    private ulong _prevIdle, _prevKernel, _prevUser;
    private bool _hasPrevCpu;
    // SYS-9: per-process CPU-time stamps for delta sampling (pid → ticks).
    private readonly Dictionary<int, long> _procCpuStamps = new();
    private DateTime _procCpuStampedAt = DateTime.MinValue;
    private ulong _prevDown, _prevUp;
    private DateTime _prevNetworkAt = DateTime.UtcNow;
    private bool _hasPrevNetwork;

    private PerformanceCounter? _networkDown, _networkUp;
    private readonly object _counterGate = new();
    private GpuPdh? _gpuPdh;
    private long _gpuSampleCount;
    private long _gpuLastOpenAttempt = long.MinValue / 2;
    private long _gpuOpenedAtSample;
    // SYS-10/11: LUID key ("HIGH,LOW" hex) → (DXGI description, dedicated
    // video memory bytes). Built lazily on the first miss and rebuilt on
    // later misses (throttled to every ~60 samples); a same-LUID change
    // (driver update while running) stays stale until restart — self-heals
    // for any genuinely new adapter via the miss path.
    private Dictionary<string, (string Name, ulong DedicatedBytes)> _gpuAdapterNames = new();
    private long _gpuNamesLastAttempt = long.MinValue / 2;

    public SystemSnapshot Sample()
    {
        double cpu = SampleCpu();
        var (memPct, used, total) = SampleMemory();
        var (driveName, drivePct) = SampleDrive();
        var (batteryPct, batteryState, batteryOnAc, batteryCharging) = SampleBattery();
        var (down, up) = SampleNetwork();
        var (gpuPercent, gpuAdapterName, gpuAdapterMemoryBytes) = SampleGpu();

        return new SystemSnapshot(
            CpuPercent: cpu,
            MemoryPercent: memPct,
            MemoryUsedBytes: used,
            MemoryTotalBytes: total,
            GpuPercent: gpuPercent,
            PrimaryDriveName: driveName,
            PrimaryDriveUsedPercent: drivePct,
            BatteryPercent: batteryPct,
            BatteryState: batteryState,
            NetworkDownMbpsLabel: down,
            NetworkUpMbpsLabel: up,
            Timestamp: DateTimeOffset.Now,
            Uptime: TimeSpan.FromMilliseconds(GetTickCount64()),
            BatteryRemaining: SampleBatteryRemaining(),
            Drives: SampleDrives(),
            // SYS-7: name of the instance the counters are bound to (set by
            // the NET-1 probe inside SampleNetwork above); null pre-probe.
            NetworkAdapterName: _networkInstance,
            BatteryOnAcPower: batteryOnAc,
            BatteryIsCharging: batteryCharging,
            // SYS-10/11: adapter owning the busiest engine (DXGI name + VRAM).
            GpuAdapterName: gpuAdapterName,
            GpuAdapterMemoryBytes: gpuAdapterMemoryBytes);
    }

    private double SampleCpu()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
        {
            return 0;
        }

        ulong i = idle.ToUlong(), k = kernel.ToUlong(), u = user.ToUlong();
        if (!_hasPrevCpu)
        {
            _prevIdle = i; _prevKernel = k; _prevUser = u; _hasPrevCpu = true;
            return 0;
        }

        double? pct = CpuUsageCalculator.Compute(_prevIdle, _prevKernel, _prevUser, i, k, u);
        _prevIdle = i; _prevKernel = k; _prevUser = u;
        return pct ?? _lastCpu;
    }

    private double _lastCpu;

    private (double Pct, ulong Used, ulong Total) SampleMemory()
    {
        var status = new MEMORYSTATUSEX();
        if (!GlobalMemoryStatusEx(status))
        {
            return (0, 0, 0);
        }

        ulong used = status.ullTotalPhys >= status.ullAvailPhys
            ? status.ullTotalPhys - status.ullAvailPhys
            : 0;
        return (MemoryUsageCalculator.PercentUsed(status.ullTotalPhys, status.ullAvailPhys), used, status.ullTotalPhys);
    }

    private (string? Name, double? UsedPct) SampleDrive()
    {
        try
        {
            string? systemRoot = Path.GetPathRoot(Environment.SystemDirectory);
            var drive = DriveInfo.GetDrives().FirstOrDefault(d =>
                d.IsReady && string.Equals(d.Name, systemRoot, StringComparison.OrdinalIgnoreCase))
                ?? DriveInfo.GetDrives().FirstOrDefault(d => d.IsReady);
            if (drive is null || drive.TotalSize == 0)
            {
                return (null, null);
            }

            double usedPct = 100.0 * (drive.TotalSize - drive.AvailableFreeSpace) / drive.TotalSize;
            return (drive.Name.TrimEnd('\\'), usedPct);
        }
        catch
        {
            return (null, null);
        }
    }

    /// <summary>SYS-6: every ready fixed drive with its used percent.
    /// Per-drive failures (unready/network oddities) skip that drive;
    /// the formatter orders and caps for display.</summary>
    private static IReadOnlyList<DriveUsage> SampleDrives()
    {
        var result = new List<DriveUsage>();
        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch
        {
            return result;
        }

        foreach (DriveInfo drive in drives)
        {
            // Per-drive isolation (SYS-6 review): one stale/hung volume
            // must not abort enumeration of the remaining drives.
            try
            {
                if (!drive.IsReady || drive.DriveType != DriveType.Fixed || drive.TotalSize <= 0)
                {
                    continue;
                }

                double usedPct = 100.0 * (drive.TotalSize - drive.AvailableFreeSpace) / drive.TotalSize;
                result.Add(new DriveUsage(drive.Name.TrimEnd('\\'), usedPct));
            }
            catch { /* skip this drive */ }
        }

        return result;
    }

    private (int? Pct, string? State, bool OnAc, bool Charging) SampleBattery()
    {
        var status = System.Windows.Forms.SystemInformation.PowerStatus;
        // SYS-8 review: a desktop without a battery reports Online + 100% —
        // never fabricate a charge line for hardware that isn't there.
        if (status.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Unknown
            || status.BatteryChargeStatus.HasFlag(System.Windows.Forms.BatteryChargeStatus.NoSystemBattery))
        {
            return (null, null, false, false);
        }

        int? pct = status.BatteryLifePercent >= 0 && status.BatteryLifePercent <= 1
            ? (int)Math.Round(status.BatteryLifePercent * 100)
            : null;
        bool onAc = status.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Online;
        bool charging = status.BatteryChargeStatus.HasFlag(System.Windows.Forms.BatteryChargeStatus.Charging);
        string state = onAc ? (charging ? "Charging" : "On AC") : "On battery";
        return (pct, state, onAc, charging);
    }

    /// <summary>SYS-4: estimated seconds of battery runtime left, or null when
    /// the OS has no estimate (BatteryLifeTime = -1 while on AC / unknown).
    /// Only meaningful while discharging; the formatter hides nulls.</summary>
    private static TimeSpan? SampleBatteryRemaining()
    {
        try
        {
            if (!GetSystemPowerStatus(out SYSTEM_POWER_STATUS power))
            {
                return null;
            }

            // Defense in depth (review): the estimate is a DISCHARGE
            // runtime — on AC (ACLineStatus != 0) some OEM drivers report
            // charge/full-life numbers instead of the documented -1, which
            // would fabricate a misleading suffix. Gate on the AC line and
            // map the (uint)-1 "no estimate" sentinel before conversion.
            if (power.ACLineStatus != 0 || power.BatteryLifeTime == uint.MaxValue)
            {
                return null;
            }

            return TimeSpan.FromSeconds(power.BatteryLifeTime);
        }
        catch
        {
            return null;
        }
    }

    private string? _networkInstance;
    private long _networkSampleCount;

    private (double DownMbps, double UpMbps) SampleNetwork()
    {
        lock (_counterGate)
        {
            try
            {
                _networkSampleCount++;
                if (_networkInstance is null || _networkSampleCount % 30 == 0)
                {
                    RefreshNetworkInstance();
                }

                if (_networkInstance is null) return (0, 0);

                _networkDown ??= new PerformanceCounter("Network Interface", "Bytes Received/sec", _networkInstance);
                _networkUp ??= new PerformanceCounter("Network Interface", "Bytes Sent/sec", _networkInstance);
                float downBytes = _networkDown.NextValue();
                float upBytes = _networkUp.NextValue();
                return (downBytes * 8 / 1_000_000.0, upBytes * 8 / 1_000_000.0);
            }
            catch
            {
                return (0, 0);
            }
        }
    }

    /// <summary>
    /// Probes every NIC instance once and picks the traffic-carrying one via
    /// <see cref="NetworkInstanceSelector"/> (NET-1/KI-5: the first instance is
    /// often an idle virtual adapter). Switching instances disposes the old
    /// counters so handles don't leak; PDH rate counters restart on the new
    /// instance, so one sample may read 0 after a switch — acceptable.
    /// </summary>
    private void RefreshNetworkInstance()
    {
        try
        {
            var category = new PerformanceCounterCategory("Network Interface");
            var instances = category.GetInstanceNames();
            if (instances.Length == 0) return;

            var candidates = new List<(string Name, double Activity)>();
            foreach (string name in instances)
            {
                try
                {
                    using var down = new PerformanceCounter("Network Interface", "Bytes Received/sec", name);
                    using var up = new PerformanceCounter("Network Interface", "Bytes Sent/sec", name);
                    double activity = down.NextValue() + up.NextValue();
                    candidates.Add((name, activity));
                }
                catch { /* skip unreadable instance */ }
            }

            string? best = NetworkInstanceSelector.PickActive(candidates);
            if (best is null || best == _networkInstance) return;

            _networkInstance = best;
            _networkDown?.Dispose();
            _networkUp?.Dispose();
            _networkDown = null;
            _networkUp = null;
            FileLogger.Write($"network: active instance -> {best}");
        }
        catch
        {
            // Keep the previous instance/counters; retry next refresh window.
        }
    }

    private (double? Percent, string? AdapterName, ulong? AdapterMemoryBytes) SampleGpu()
    {
        // SYS-2: PDH "GPU Engine(*) Utilization Percentage". Max across engine
        // instances approximates "time any engine was busy". Never fabricated:
        // unavailable/invalid PDH data => null, UI shows "—".
        // Open failures are often transient (counters not ready at boot), so
        // retry opening every ~30 samples instead of latching off forever.
        // SYS-10: also returns the winning engine's adapter name (DXGI by
        // LUID); unresolved names return null, never a guess.
        try
        {
            lock (_counterGate)
            {
                _gpuSampleCount++;
                // Open when missing (retry every ~30 samples for transient failures),
                // refresh every ~60 samples (GPU Engine instances are created lazily
                // per process — a cached list would miss later workloads), and reopen
                // immediately when collection keeps failing (driver reset/TDR).
                bool needOpen = _gpuPdh is null && _gpuSampleCount - _gpuLastOpenAttempt >= 30;
                bool needRefresh = _gpuPdh is not null
                    && (_gpuSampleCount - _gpuOpenedAtSample >= 60
                        || _gpuPdh.ConsecutiveCollectFailures >= 3);
                if (needOpen || needRefresh)
                {
                    _gpuLastOpenAttempt = _gpuSampleCount;
                    _gpuPdh?.Dispose();
                    _gpuPdh = GpuPdh.TryOpen();
                    if (_gpuPdh is not null)
                    {
                        _gpuOpenedAtSample = _gpuSampleCount;
                    }
                }

                var (percent, luidKey) = _gpuPdh?.SampleMaxPercent() ?? (null, null);
                string? adapterName = null;
                ulong? adapterMemoryBytes = null;
                if (luidKey is not null)
                {
                    (adapterName, adapterMemoryBytes) = ResolveGpuAdapterLocked(luidKey);
                }

                return (percent, adapterName, adapterMemoryBytes);
            }
        }
        catch (Exception ex)
        {
            FileLogger.Write($"gpu pdh sample failed: {ex.Message}");
            lock (_counterGate)
            {
                _gpuPdh?.Dispose();
                _gpuPdh = null; // reopen on a later sample window
            }

            return (null, null, null);
        }
    }

    /// <summary>
    /// SYS-10/11: (name, dedicated bytes) lookup by LUID key. Caller holds
    /// _counterGate. The DXGI map is rebuilt lazily (first miss) and retried
    /// at most every ~60 samples, so a transient DXGI failure cannot
    /// stampede CreateDXGI calls. Bytes pass through verbatim (0 stays 0 —
    /// the formatter decides to omit the suffix).
    /// </summary>
    private (string? Name, ulong? DedicatedBytes) ResolveGpuAdapterLocked(string luidKey)
    {
        if (_gpuAdapterNames.TryGetValue(luidKey, out var hit))
        {
            return (hit.Name, hit.DedicatedBytes);
        }

        if (_gpuSampleCount - _gpuNamesLastAttempt < 60)
        {
            return (null, null);
        }

        _gpuNamesLastAttempt = _gpuSampleCount;
        _gpuAdapterNames = DxgiAdapters.TryGetAdapterNames();
        return _gpuAdapterNames.TryGetValue(luidKey, out var rebuilt)
            ? (rebuilt.Name, rebuilt.DedicatedBytes)
            : (null, null);
    }

    private ProcessInfo? _lastTopCpu;
    private static readonly TimeSpan TopCpuMinInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// SYS-12: ONE enumeration producing both rankings the System card
    /// shows — top-by-memory (working set) and top-by-CPU% over the sampler
    /// window (SYS-9 semantics unchanged: per-pid TotalProcessorTime deltas
    /// / (wall × cores), Task-Manager convention; first call only stamps
    /// the baseline → CPU winner null; inside-window calls return the
    /// cached CPU winner while memory still refreshes).
    /// Memory reads share the candidate filter with CPU: excluded
    /// pseudo-processes and processes whose name/WS reads fail are skipped
    /// for BOTH rankings (deliberate delta vs the old unfiltered memory top —
    /// kernel pseudo-processes like Memory Compression/System are not
    /// actionable user apps).
    /// UI-thread only (render tick), so stamps need no lock. Best-effort.
    /// </summary>
    public (IReadOnlyList<ProcessInfo> ByMemory, ProcessInfo? ByCpu) SampleTopProcesses(int count = 3)
    {
        ProcessInfo? bestCpu = null;
        var memTop = new List<ProcessInfo>(Math.Max(0, count));
        try
        {
            DateTime now = DateTime.UtcNow;
            bool windowReady = _procCpuStampedAt == DateTime.MinValue
                || now - _procCpuStampedAt >= TopCpuMinInterval;
            if (!windowReady)
            {
                bestCpu = _lastTopCpu; // cached winner; memory below still refreshes
            }

            double elapsedTicks = (now - _procCpuStampedAt).Ticks;
            bool haveBaseline = windowReady && _procCpuStamps.Count > 0 && elapsedTicks > 0;
            var nextStamps = windowReady ? new Dictionary<int, long>() : _procCpuStamps;

            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    int pid = p.Id;
                    string name;
                    ulong ws;
                    try
                    {
                        name = p.ProcessName;
                        if (TopCpuFormatter.IsExcluded(name))
                        {
                            // Excluded pseudo-processes (idle/system): neither
                            // ranked nor stamped — a stamp would never be used.
                            continue;
                        }

                        ws = (ulong)Math.Max(0, p.WorkingSet64);
                    }
                    catch
                    {
                        continue; // exited between enumeration and reads
                    }

                    // Memory top: keep the best `count` by WS (insertion into
                    // a ≤3 list beats allocating a full sorted copy).
                    if (count > 0)
                    {
                        int insertAt = memTop.FindIndex(m => ws > m.WorkingSetBytes);
                        if (insertAt < 0 && memTop.Count >= count)
                        {
                            // full and not better than the worst kept entry
                        }
                        else
                        {
                            if (insertAt < 0) insertAt = memTop.Count;
                            memTop.Insert(insertAt, new ProcessInfo(name, 0, ws));
                            if (memTop.Count > count) memTop.RemoveAt(memTop.Count - 1);
                        }
                    }

                    if (!windowReady)
                    {
                        continue; // CPU window handled by cache stamp; no stamp reads now
                    }

                    long ticks;
                    try
                    {
                        ticks = p.TotalProcessorTime.Ticks;
                    }
                    catch
                    {
                        continue;
                    }

                    nextStamps[pid] = ticks; // stamp FIRST (name/ws already read above)

                    if (!haveBaseline || !_procCpuStamps.TryGetValue(pid, out long prev))
                    {
                        continue;
                    }

                    double pct = (ticks - prev) / elapsedTicks / Environment.ProcessorCount * 100.0;
                    if (pct < 0)
                    {
                        pct = 0; // counter reset / pid reuse guard
                    }

                    if (bestCpu is not null && pct < bestCpu.CpuPercent)
                    {
                        continue; // cannot win or tie — name/ws already have them anyway
                    }

                    // Lexicographic (pct, ws, name) — same tie-break as the Core picker.
                    if (bestCpu is null
                        || pct > bestCpu.CpuPercent
                        || (pct == bestCpu.CpuPercent && ws > bestCpu.WorkingSetBytes)
                        || (pct == bestCpu.CpuPercent && ws == bestCpu.WorkingSetBytes
                            && string.Compare(name, bestCpu.Name, StringComparison.OrdinalIgnoreCase) < 0))
                    {
                        bestCpu = new ProcessInfo(name, pct, ws);
                    }
                }
                catch { /* process exited mid-enumeration */ }
                finally { p.Dispose(); }
            }

            if (windowReady)
            {
                _procCpuStamps.Clear();
                foreach (var (pid, ticks) in nextStamps)
                {
                    _procCpuStamps[pid] = ticks;
                }

                _procCpuStampedAt = now;
                _lastTopCpu = bestCpu;
            }

            return (memTop, bestCpu);
        }
        catch
        {
            return (memTop, bestCpu);
        }
    }

    public void Dispose()
    {
        _networkDown?.Dispose();
        _networkUp?.Dispose();
        _gpuPdh?.Dispose();
    }
}

/// <summary>
/// PDH query over "GPU Engine(*) Utilization Percentage" (SYS-2).
/// Signatures verified against Windows SDK pdh.h (10.0.26100).
/// Expanded instance paths are cached at open; each sample collects data
/// and reads formatted doubles. First sample after opening is invalid by
/// PDH design (rate counters need two samples) — callers get null then.
/// </summary>
internal sealed class GpuPdh : IDisposable
{
    private const uint PDH_FMT_DOUBLE = 0x00000200;
    private const uint PDH_CSTATUS_VALID_DATA = 0x00000000;
    private const string WildcardPath = @"\GPU Engine(*)\Utilization Percentage";

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE
    {
        public uint CStatus;
        public double DoubleValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint PdhOpenQueryW(IntPtr userData, IntPtr reserved, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll", SetLastError = true)]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", SetLastError = true)]
    private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out PDH_FMT_COUNTERVALUE value);

    [DllImport("pdh.dll", SetLastError = true)]
    private static extern uint PdhCloseQuery(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint PdhExpandWildCardPathW(string? dataSource, string wildcardPath,
        [Out] char[]? expandedPathList, ref uint pathListLength, uint flags);

    private IntPtr _query;
    private readonly List<IntPtr> _counters = new();
    // SYS-10: normalized LUID key per counter ("HIGH,LOW" hex), parallel to
    // _counters (same index); null entries = instance without a parseable
    // luid_ segment — such counters still count toward the max percent.
    private readonly List<string?> _luidKeys = new();

    private GpuPdh(IntPtr query, List<IntPtr> counters, List<string?> luidKeys)
    {
        _query = query;
        _counters = counters;
        _luidKeys = luidKeys;
    }

    /// <returns>null when PDH/GPU counters are unavailable (caller then stays "—").</returns>
    public static GpuPdh? TryOpen()
    {
        IntPtr query = IntPtr.Zero;
        bool handedOff = false;
        try
        {
            if (PdhOpenQueryW(IntPtr.Zero, IntPtr.Zero, out query) != 0 || query == IntPtr.Zero)
            {
                FileLogger.Write("gpu pdh: PdhOpenQuery failed");
                return null;
            }

            var paths = ExpandWildcard(WildcardPath);
            if (paths.Count == 0)
            {
                FileLogger.Write("gpu pdh: no GPU Engine instances found");
                return null; // finally closes the query
            }

            var counters = new List<IntPtr>();
            var luidKeys = new List<string?>();
            foreach (string path in paths)
            {
                if (PdhAddEnglishCounterW(query, path, IntPtr.Zero, out var counter) == 0 && counter != IntPtr.Zero)
                {
                    counters.Add(counter);
                    luidKeys.Add(ExtractLuidKey(path));
                }
            }

            if (counters.Count == 0)
            {
                return null; // finally closes the query
            }

            var result = new GpuPdh(query, counters, luidKeys);
            handedOff = true;
            return result;
        }
        catch (Exception ex)
        {
            FileLogger.Write($"gpu pdh open failed: {ex.Message}");
            return null;
        }
        finally
        {
            if (!handedOff && query != IntPtr.Zero)
            {
                PdhCloseQuery(query); // no leak on any failure path
            }
        }
    }

    /// <summary>PDH_MORE_DATA (0x800007D2): expected answer to the sizing call.</summary>
    private const uint PDH_MORE_DATA = 0x800007D2;

    private static List<string> ExpandWildcard(string wildcardPath)
    {
        // Bounded retry: a new GPU Engine instance appearing between the sizing
        // and fill calls makes the fill return PDH_MORE_DATA with a bigger length.
        uint length = 0;
        char[]? buffer = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint status = PdhExpandWildCardPathW(null, wildcardPath, buffer, ref length, 0);
            if (status == PDH_MORE_DATA)
            {
                if (length == 0) break;
                buffer = new char[length];
                continue;
            }

            if (status != 0 || buffer is null)
            {
                FileLogger.Write($"gpu pdh: expand status=0x{status:X8} len={length}");
                return new List<string>();
            }

            var result = new List<string>();
            int start = 0;
            for (int i = 0; i < buffer.Length; i++)
            {
                if (buffer[i] == '\0')
                {
                    if (i > start)
                    {
                        result.Add(new string(buffer, start, i - start));
                    }

                    start = i + 1;
                }
            }

            return result;
        }

        FileLogger.Write("gpu pdh: expand did not converge after 3 attempts");
        return new List<string>();
    }

    /// <summary>Consecutive PdhCollectQueryData failures (caller reopens at >= 3).</summary>
    public int ConsecutiveCollectFailures { get; private set; }

    /// <summary>
    /// SYS-10: instance path "…(pid_N_luid_0xHIGH_0xLOW_phys_…)…" → normalized
    /// key "HIGH,LOW" (the same pair DXGI exposes as AdapterLuid). The PDH
    /// segment order is High first; any shape change yields null instead of
    /// a wrong key — the caller then simply cannot name the adapter.
    /// </summary>
    internal static string? ExtractLuidKey(string? instancePath)
    {
        if (string.IsNullOrEmpty(instancePath))
        {
            return null;
        }

        int marker = instancePath.IndexOf("luid_0x", StringComparison.OrdinalIgnoreCase);
        if (marker < 0)
        {
            return null;
        }

        int firstStart = marker + "luid_0x".Length;
        int firstEnd = instancePath.IndexOf('_', firstStart);
        if (firstEnd < 0 || !TryParseHexUnsigned(instancePath.AsSpan(firstStart, firstEnd - firstStart), out uint high))
        {
            return null;
        }

        int secondStart = firstEnd + 1;
        if (secondStart + 2 > instancePath.Length
            || instancePath[secondStart] != '0'
            || (instancePath[secondStart + 1] != 'x' && instancePath[secondStart + 1] != 'X'))
        {
            return null;
        }

        int secondEnd = instancePath.IndexOf('_', secondStart + 2);
        if (secondEnd < 0
            || !TryParseHexUnsigned(instancePath.AsSpan(secondStart + 2, secondEnd - (secondStart + 2)), out uint low))
        {
            return null;
        }

        return $"{high:X8},{low:X8}";
    }

    private static bool TryParseHexUnsigned(ReadOnlySpan<char> hex, out uint value)
    {
        value = 0;
        if (hex.Length == 0 || hex.Length > 8)
        {
            return false;
        }

        foreach (char c in hex)
        {
            int digit = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'a' and <= 'f' => c - 'a' + 10,
                >= 'A' and <= 'F' => c - 'A' + 10,
                _ => -1,
            };
            if (digit < 0)
            {
                return false;
            }

            value = (value << 4) | (uint)digit;
        }

        return true;
    }

    /// <summary>
    /// Max utilization across engines plus the LUID key of the winning
    /// counter (SYS-10; null when the winner carries no parseable luid_ or
    /// no data is valid yet). Ties keep the first counter — stable and
    /// good enough for naming the busiest adapter.
    /// </summary>
    public (double? Percent, string? LuidKey) SampleMaxPercent()
    {
        uint collectStatus = PdhCollectQueryData(_query);
        if (collectStatus != 0)
        {
            ConsecutiveCollectFailures++;
            if (ConsecutiveCollectFailures is 1 or 30)
            {
                FileLogger.Write($"gpu pdh: collect failed status=0x{collectStatus:X8} (streak {ConsecutiveCollectFailures})");
            }

            return (null, null);
        }

        ConsecutiveCollectFailures = 0;

        double max = 0;
        string? winningLuid = null;
        bool any = false;
        for (int i = 0; i < _counters.Count; i++)
        {
            uint status = PdhGetFormattedCounterValue(_counters[i], PDH_FMT_DOUBLE, out _, out var value);
            if (status == 0 && value.CStatus == PDH_CSTATUS_VALID_DATA && double.IsFinite(value.DoubleValue))
            {
                if (!any || value.DoubleValue > max)
                {
                    max = value.DoubleValue;
                    winningLuid = _luidKeys[i];
                }

                any = true;
            }
        }

        return any ? (Math.Clamp(max, 0, 100), winningLuid) : (null, null);
    }

    public void Dispose()
    {
        if (_query != IntPtr.Zero)
        {
            PdhCloseQuery(_query);
            _query = IntPtr.Zero;
        }

        _counters.Clear();
        _luidKeys.Clear();
    }
}

/// <summary>
/// SYS-10: DXGI adapter enumeration via raw vtable slot calls (factory
/// EnumAdapters = slot 7, adapter GetDesc = slot 8 — verified live against
/// the SDK 10.0.26100 headers; RCW interfaces are avoided so the slots stay
/// explicit). Returns LUID key ("HIGH,LOW" hex, same normalization as
/// <see cref="GpuPdh.ExtractLuidKey"/>) → adapter description. Any failure
/// yields an empty map: names are never guessed. All COM pointers released.
/// </summary>
internal static class DxgiAdapters
{
    private const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);

    private static readonly Guid Factory1Iid = new("770aae78-f26f-4dba-a829-253c83d1b387");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC
    {
        // dxgi.h: WCHAR Description[128] + 4×UINT + 3×SIZE_T + LUID + UINT.
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
        public uint Flags;
    }

    // By-value Guid: a readonly static field cannot be passed by ref (CS0199);
    // the 16-byte copy is irrelevant for a one-shot enum.
    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(Guid riid, out IntPtr ppFactory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdaptersDelegate(IntPtr self, uint adapter, out IntPtr ppAdapter);

    // Raw IntPtr buffer: an "out struct" marshaled parameter would land in
    // a stub-owned temp, never in the caller's buffer (probe-verified).
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDescDelegate(IntPtr self, IntPtr desc);

    // SYS-11: values carry (description, dedicated video memory bytes); the
    // bytes are kept verbatim — 0 for shared-only adapters, the formatter
    // decides whether to show a suffix.
    public static Dictionary<string, (string Name, ulong DedicatedBytes)> TryGetAdapterNames()
    {
        var names = new Dictionary<string, (string Name, ulong DedicatedBytes)>(StringComparer.OrdinalIgnoreCase);
        IntPtr factory = IntPtr.Zero;
        try
        {
            int hr = CreateDXGIFactory1(Factory1Iid, out factory);
            if (hr != 0 || factory == IntPtr.Zero)
            {
                FileLogger.Write($"dxgi: CreateDXGIFactory1 failed hr=0x{hr:X8}");
                return names;
            }

            var enumAdapters = Slot<EnumAdaptersDelegate>(factory, 7);
            int descSize = Marshal.SizeOf<DXGI_ADAPTER_DESC>();
            for (uint i = 0; ; i++)
            {
                int enumHr = enumAdapters(factory, i, out IntPtr adapter);
                if (enumHr == DXGI_ERROR_NOT_FOUND)
                {
                    break;
                }

                if (enumHr != 0 || adapter == IntPtr.Zero)
                {
                    // Defensive: a non-conforming driver could hand back a
                    // pointer with a failure HRESULT — release before break.
                    if (adapter != IntPtr.Zero)
                    {
                        Marshal.Release(adapter);
                    }

                    FileLogger.Write($"dxgi: EnumAdapters({i}) failed hr=0x{enumHr:X8}");
                    break;
                }

                try
                {
                    var getDesc = Slot<GetDescDelegate>(adapter, 8);
                    IntPtr buffer = Marshal.AllocHGlobal(descSize);
                    try
                    {
                        // Zero-filled: a partial fill must not leak stale text.
                        Marshal.Copy(new byte[descSize], 0, buffer, descSize);
                        int descHr = getDesc(adapter, buffer);
                        if (descHr == 0)
                        {
                            var desc = Marshal.PtrToStructure<DXGI_ADAPTER_DESC>(buffer);
                            string? text = desc.Description?.Trim();
                            if (!string.IsNullOrEmpty(text))
                            {
                                string key = $"{unchecked((uint)desc.AdapterLuidHigh):X8},{desc.AdapterLuidLow:X8}";
                                names[key] = (text, desc.DedicatedVideoMemory.ToUInt64());
                            }
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buffer);
                    }
                }
                finally
                {
                    Marshal.Release(adapter);
                }
            }

            return names;
        }
        catch (Exception ex)
        {
            FileLogger.Write($"dxgi enumerate failed: {ex.Message}");
            return names;
        }
        finally
        {
            if (factory != IntPtr.Zero)
            {
                Marshal.Release(factory);
            }
        }
    }

    private static TDelegate Slot<TDelegate>(IntPtr comObject, int index) where TDelegate : Delegate
    {
        IntPtr vtbl = Marshal.ReadIntPtr(comObject);
        IntPtr fn = Marshal.ReadIntPtr(vtbl, index * IntPtr.Size);
        return (TDelegate)(object)Marshal.GetDelegateForFunctionPointer(fn, typeof(TDelegate));
    }
}
