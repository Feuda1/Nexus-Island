namespace Nexus.Core;

/// <summary>
/// Pure CPU usage math from two <c>GetSystemTimes</c> samples.
/// Extracted from Win32 so it can be tested without Windows APIs.
/// </summary>
public static class CpuUsageCalculator
{
    /// <returns>Busy percentage 0..100, or null when the delta is not computable yet.</returns>
    public static double? Compute(
        ulong prevIdle, ulong prevKernel, ulong prevUser,
        ulong nextIdle, ulong nextKernel, ulong nextUser)
    {
        ulong idleDelta = nextIdle - prevIdle;
        ulong kernelDelta = nextKernel - prevKernel;
        ulong userDelta = nextUser - prevUser;

        ulong totalDelta = kernelDelta + userDelta;
        if (totalDelta == 0 || idleDelta > totalDelta)
        {
            return null;
        }

        double busy = 100.0 * (totalDelta - idleDelta) / totalDelta;
        return Math.Clamp(busy, 0, 100);
    }
}

/// <summary>RAM usage from raw counters (avoids float division surprises in callers).</summary>
public static class MemoryUsageCalculator
{
    public static double PercentUsed(ulong totalBytes, ulong availableBytes)
    {
        if (totalBytes == 0)
        {
            return 0;
        }

        double used = 100.0 * (1.0 - (double)availableBytes / totalBytes);
        return Math.Clamp(used, 0, 100);
    }
}

/// <summary>Network throughput from a byte-counter delta and elapsed time.</summary>
public static class NetworkThroughputCalculator
{
    /// <returns>Megabytes per second, or 0 when elapsed is not positive.</returns>
    public static double MegaBytesPerSecond(ulong prevBytes, ulong nextBytes, double elapsedSeconds)
    {
        if (elapsedSeconds <= 0 || nextBytes < prevBytes)
        {
            return 0;
        }

        return (nextBytes - prevBytes) / elapsedSeconds / (1024.0 * 1024.0);
    }
}

/// <summary>Snapshot of system indicators shown by the System module.</summary>
public sealed record SystemSnapshot(
    double CpuPercent,
    double MemoryPercent,
    ulong MemoryUsedBytes,
    ulong MemoryTotalBytes,
    double? GpuPercent,
    string? PrimaryDriveName,
    double? PrimaryDriveUsedPercent,
    int? BatteryPercent,
    string? BatteryState,
    double NetworkDownMbpsLabel,
    double NetworkUpMbpsLabel,
    DateTimeOffset Timestamp);

/// <summary>One row of the "top processes" list (filled when available).</summary>
public sealed record ProcessInfo(string Name, double CpuPercent, ulong WorkingSetBytes);

/// <summary>Human-readable byte formatting shared by shell and tests.</summary>
public static class ByteFormatter
{
    public static string Format(ulong bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{bytes} B"
            : $"{value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} {units[unit]}";
    }
}
