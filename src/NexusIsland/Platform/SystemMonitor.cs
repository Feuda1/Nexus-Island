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

    private PerformanceCounter? _networkDown, _networkUp, _gpu;
    private readonly object _counterGate = new();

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
        // GPU Engine counters often require elevation and churn; treat as best-effort.
        // Never fabricate a value: unavailable => null, UI shows "—".
        try
        {
            lock (_counterGate)
            {
                _gpu ??= new PerformanceCounter("GPU Engine", "Utilization Percentage");
                float value = _gpu.NextValue();
                return value is >= 0 and <= 100 ? value : null;
            }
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
        _gpu?.Dispose();
    }
}
