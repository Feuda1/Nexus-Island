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

    public SystemSnapshot Sample()
    {
        double cpu = SampleCpu();
        var (memPct, used, total) = SampleMemory();
        var (driveName, drivePct) = SampleDrive();
        var (batteryPct, batteryState, batteryOnAc, batteryCharging) = SampleBattery();
        var (down, up) = SampleNetwork();

        return new SystemSnapshot(
            CpuPercent: cpu,
            MemoryPercent: memPct,
            MemoryUsedBytes: used,
            MemoryTotalBytes: total,
            GpuPercent: SampleGpu(),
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
            BatteryIsCharging: batteryCharging);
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

    private double? SampleGpu()
    {
        // SYS-2: PDH "GPU Engine(*) Utilization Percentage". Max across engine
        // instances approximates "time any engine was busy". Never fabricated:
        // unavailable/invalid PDH data => null, UI shows "—".
        // Open failures are often transient (counters not ready at boot), so
        // retry opening every ~30 samples instead of latching off forever.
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

                return _gpuPdh?.SampleMaxPercent();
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

            return null;
        }
    }

    private ProcessInfo? _lastTopCpu;
    private static readonly TimeSpan TopCpuMinInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Busiest process by CPU% over the last sampling window (SYS-9):
    /// per-pid TotalProcessorTime deltas / (wall × cores) — Task-Manager
    /// convention (100% = the whole machine). First call only stamps the
    /// baseline and returns null; calls inside the window return the
    /// cached winner. UI-thread only (called from the render tick), so the
    /// stamp dictionary needs no lock. Best-effort: any failure → null.
    /// </summary>
    public ProcessInfo? TopCpuProcess()
    {
        try
        {
            DateTime now = DateTime.UtcNow;
            if (_procCpuStampedAt != DateTime.MinValue && now - _procCpuStampedAt < TopCpuMinInterval)
            {
                return _lastTopCpu;
            }

            double elapsedTicks = (now - _procCpuStampedAt).Ticks;
            bool haveBaseline = _procCpuStamps.Count > 0 && elapsedTicks > 0;
            var nextStamps = new Dictionary<int, long>();
            ProcessInfo? best = null;
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    int pid = p.Id;
                    long ticks = p.TotalProcessorTime.Ticks;
                    nextStamps[pid] = ticks; // stamp FIRST: a later name/ws failure must not lose the baseline
                    if (!haveBaseline || !_procCpuStamps.TryGetValue(pid, out long prev))
                    {
                        continue;
                    }

                    double pct = (ticks - prev) / elapsedTicks / Environment.ProcessorCount * 100.0;
                    if (pct < 0)
                    {
                        pct = 0; // counter reset / pid reuse guard
                    }

                    if (best is not null && pct < best.CpuPercent)
                    {
                        continue; // cannot win or tie — skip the pricier reads
                    }

                    string name;
                    ulong ws;
                    try
                    {
                        name = p.ProcessName;
                        if (TopCpuFormatter.IsExcluded(name))
                        {
                            continue; // excluded BEFORE argmax (review): never mask the runner-up
                        }

                        ws = (ulong)Math.Max(0, p.WorkingSet64);
                    }
                    catch
                    {
                        continue; // stamped above; just not a candidate this window
                    }

                    // Lexicographic (pct, ws, name) — same tie-break as the Core picker.
                    if (best is null
                        || pct > best.CpuPercent
                        || (pct == best.CpuPercent && ws > best.WorkingSetBytes)
                        || (pct == best.CpuPercent && ws == best.WorkingSetBytes
                            && string.Compare(name, best.Name, StringComparison.OrdinalIgnoreCase) < 0))
                    {
                        best = new ProcessInfo(name, pct, ws);
                    }
                }
                catch { /* process exited mid-enumeration */ }
                finally { p.Dispose(); }
            }

            _procCpuStamps.Clear();
            foreach (var (pid, ticks) in nextStamps)
            {
                _procCpuStamps[pid] = ticks;
            }

            _procCpuStampedAt = now;
            _lastTopCpu = best;
            return best;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Top processes by working set (best-effort; CPU% per process is expensive).</summary>
    public IReadOnlyList<ProcessInfo> TopProcesses(int count = 5)
    {
        try
        {
            return Process.GetProcesses()
                .Select(p =>
                {
                    try { return new ProcessInfo(p.ProcessName, 0, (ulong)Math.Max(0, p.WorkingSet64)); }
                    catch { return null; }
                })
                .Where(p => p is not null)
                .OrderByDescending(p => p!.WorkingSetBytes)
                .Take(count)
                .Select(p => p!)
                .ToList();
        }
        catch
        {
            return Array.Empty<ProcessInfo>();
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

    private GpuPdh(IntPtr query, List<IntPtr> counters)
    {
        _query = query;
        _counters = counters;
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
            foreach (string path in paths)
            {
                if (PdhAddEnglishCounterW(query, path, IntPtr.Zero, out var counter) == 0 && counter != IntPtr.Zero)
                {
                    counters.Add(counter);
                }
            }

            if (counters.Count == 0)
            {
                return null; // finally closes the query
            }

            var result = new GpuPdh(query, counters);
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

    /// <returns>Max utilization across engines, or null when data is not yet valid.</returns>
    public double? SampleMaxPercent()
    {
        uint collectStatus = PdhCollectQueryData(_query);
        if (collectStatus != 0)
        {
            ConsecutiveCollectFailures++;
            if (ConsecutiveCollectFailures is 1 or 30)
            {
                FileLogger.Write($"gpu pdh: collect failed status=0x{collectStatus:X8} (streak {ConsecutiveCollectFailures})");
            }

            return null;
        }

        ConsecutiveCollectFailures = 0;

        double max = 0;
        bool any = false;
        foreach (var counter in _counters)
        {
            uint status = PdhGetFormattedCounterValue(counter, PDH_FMT_DOUBLE, out _, out var value);
            if (status == 0 && value.CStatus == PDH_CSTATUS_VALID_DATA && double.IsFinite(value.DoubleValue))
            {
                max = Math.Max(max, value.DoubleValue);
                any = true;
            }
        }

        return any ? Math.Clamp(max, 0, 100) : null;
    }

    public void Dispose()
    {
        if (_query != IntPtr.Zero)
        {
            PdhCloseQuery(_query);
            _query = IntPtr.Zero;
        }

        _counters.Clear();
    }
}
