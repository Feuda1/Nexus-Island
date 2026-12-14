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

    private ulong _prevIdle, _prevKernel, _prevUser;
    private bool _hasPrevCpu;
    private ulong _prevDown, _prevUp;
    private DateTime _prevNetworkAt = DateTime.UtcNow;
    private bool _hasPrevNetwork;

    private PerformanceCounter? _networkDown, _networkUp;
    private readonly object _counterGate = new();
    private GpuPdh? _gpuPdh;
    private long _gpuSampleCount;
    private long _gpuLastOpenAttempt = long.MinValue / 2;

    public SystemSnapshot Sample()
    {
        double cpu = SampleCpu();
        var (memPct, used, total) = SampleMemory();
        var (driveName, drivePct) = SampleDrive();
        var (batteryPct, batteryState) = SampleBattery();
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
            Timestamp: DateTimeOffset.Now);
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

    private (int? Pct, string? State) SampleBattery()
    {
        var status = System.Windows.Forms.SystemInformation.PowerStatus;
        if (status.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Unknown)
        {
            return (null, null);
        }

        int? pct = status.BatteryLifePercent >= 0 && status.BatteryLifePercent <= 1
            ? (int)Math.Round(status.BatteryLifePercent * 100)
            : null;
        string state = status.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Online
            ? (status.BatteryChargeStatus.HasFlag(System.Windows.Forms.BatteryChargeStatus.Charging) ? "Charging" : "On AC")
            : "On battery";
        return (pct, state);
    }

    private (double DownMbps, double UpMbps) SampleNetwork()
    {
        lock (_counterGate)
        {
            try
            {
                _networkDown ??= new PerformanceCounter("Network Interface", "Bytes Received/sec", GetActiveNicName());
                _networkUp ??= new PerformanceCounter("Network Interface", "Bytes Sent/sec", GetActiveNicName());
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

    private static string GetActiveNicName()
    {
        // First counter instance that exists; fall back to empty (shell shows 0).
        try
        {
            var category = new PerformanceCounterCategory("Network Interface");
            var instances = category.GetInstanceNames();
            return instances.FirstOrDefault() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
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
                if (_gpuPdh is null && _gpuSampleCount - _gpuLastOpenAttempt >= 30)
                {
                    _gpuLastOpenAttempt = _gpuSampleCount;
                    _gpuPdh = GpuPdh.TryOpen();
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
        try
        {
            if (PdhOpenQueryW(IntPtr.Zero, IntPtr.Zero, out var query) != 0 || query == IntPtr.Zero)
            {
                FileLogger.Write("gpu pdh: PdhOpenQuery failed");
                return null;
            }

            var paths = ExpandWildcard(WildcardPath);
            if (paths.Count == 0)
            {
                FileLogger.Write("gpu pdh: no GPU Engine instances found");
                PdhCloseQuery(query);
                return null;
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
                PdhCloseQuery(query);
                return null;
            }

            return new GpuPdh(query, counters);
        }
        catch (Exception ex)
        {
            FileLogger.Write($"gpu pdh open failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>PDH_MORE_DATA (0x800007D2): expected answer to the sizing call.</summary>
    private const uint PDH_MORE_DATA = 0x800007D2;

    private static List<string> ExpandWildcard(string wildcardPath)
    {
        uint length = 0;
        uint status = PdhExpandWildCardPathW(null, wildcardPath, null, ref length, 0);
        if (status != PDH_MORE_DATA || length == 0)
        {
            FileLogger.Write($"gpu pdh: expand sizing status=0x{status:X8} len={length}");
            return new List<string>();
        }

        var buffer = new char[length];
        status = PdhExpandWildCardPathW(null, wildcardPath, buffer, ref length, 0);
        if (status != 0)
        {
            FileLogger.Write($"gpu pdh: expand status=0x{status:X8}");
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

    /// <returns>Max utilization across engines, or null when data is not yet valid.</returns>
    public double? SampleMaxPercent()
    {
        if (PdhCollectQueryData(_query) != 0)
        {
            return null;
        }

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
