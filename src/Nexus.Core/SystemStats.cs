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
    DateTimeOffset Timestamp,
    // SYS-3: how long the machine has been up (monotonic source in the
    // shell). Optional so existing constructions stay valid; null = unknown.
    TimeSpan? Uptime = null,
    // SYS-4: estimated battery runtime left while discharging; null when
    // unknown (on AC, no battery, or the OS reports no estimate).
    TimeSpan? BatteryRemaining = null,
    // SYS-6: all ready fixed drives (name + used %), fullest first.
    // Empty when drive enumeration is unavailable.
    IReadOnlyList<DriveUsage>? Drives = null,
    // SYS-7: PDH instance name of the adapter the network counters are
    // bound to (NET-1 active pick); null/empty until the first probe lands.
    string? NetworkAdapterName = null,
    // SYS-8: AC/charging facts for the battery stage suffix; both false
    // when power state is unknown.
    bool BatteryOnAcPower = false,
    bool BatteryIsCharging = false,
    // SYS-10: friendly name of the adapter owning the busiest GPU engine
    // (DXGI description matched by LUID); null until resolved.
    string? GpuAdapterName = null,
    // SYS-11: that adapter's dedicated video memory in bytes (DXGI);
    // null/0 = unknown or shared-only (iGPU) — formatter omits the suffix.
    ulong? GpuAdapterMemoryBytes = null);

/// <summary>One ready fixed drive's usage (SYS-6).</summary>
public sealed record DriveUsage(string Name, double UsedPercent);

/// <summary>Drive-list shaping for the System card (SYS-6): fullest first,
/// capped so a many-drive machine cannot flood the small card. Pure.</summary>
public static class DriveListFormatter
{
    public const int MaxShown = 2;

    public static IReadOnlyList<DriveUsage> OrderAndCap(IEnumerable<DriveUsage>? drives)
    {
        if (drives is null)
        {
            return Array.Empty<DriveUsage>();
        }

        return drives
            .Where(d => d is not null && !string.IsNullOrWhiteSpace(d.Name))
            .OrderByDescending(d => d.UsedPercent)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Take(MaxShown)
            .ToList();
    }

    /// <summary>One caption line per drive ("Диск D: занято 81%"), or "" when
    /// the list is empty so the caller-renders nothing instead of a stub.</summary>
    public static string FormatLines(IEnumerable<DriveUsage>? drives)
    {
        var ordered = OrderAndCap(drives);
        return ordered.Count == 0
            ? string.Empty
            : string.Join("\n", ordered.Select(d => $"Диск {d.Name}: занято {d.UsedPercent:0}%"));
    }
}

/// <summary>Battery-remaining suffix for the System card (SYS-4): "~2 ч 10 мин"
/// from a positive estimate; "" for unknown/non-positive values so the line
/// shows the percent alone instead of a fabricated number. Pure.</summary>
public static class BatteryFormatter
{
    public static string FormatRemaining(TimeSpan? remaining)
    {
        // Review hardening: a non-sentinel garbage estimate (broken ACPI
        // driver returning e.g. 0xFFFFFFFE seconds ≈ 136 years) must read
        // as "unknown", never as a fabricated millennia-long runtime.
        // 48h is a generous ceiling for any real battery estimate.
        if (remaining is not { } span || span <= TimeSpan.Zero || span > TimeSpan.FromHours(48))
        {
            return string.Empty;
        }

        long totalMinutes = (long)span.TotalMinutes;
        if (totalMinutes < 1)
        {
            return string.Empty;
        }

        return totalMinutes < 60
            ? $"~{totalMinutes} мин"
            : $"~{totalMinutes / 60} ч {totalMinutes % 60} мин";
    }
}

/// <summary>
/// Battery stage suffix for the System card (SYS-8): a short human stage
/// next to the percent — "· заряжается", "· полный заряд", "· низкий
/// заряд", "· критический заряд". Priority (SYS-8 review): CRITICAL
/// (≤10%) outranks everything — the Charging flag does not guarantee net
/// charging under a weak adapter, and the parenthesised state already
/// says "(Charging)", so no information is lost. Charging beats low
/// (11–25%: recovering on power); full at ≥99% on AC. Empty when the
/// percent is unknown/out-of-range or the state is unremarkable, so the
/// line stays exactly as informative as the OS data allows. Pure.
/// </summary>
public static class BatteryStageFormatter
{
    public const int CriticalPercent = 10;

    public const int LowPercent = 25;

    public const int FullPercent = 99;

    public static string FormatStageSuffix(int? percent, bool onAcPower, bool isCharging)
    {
        if (percent is not { } pct || pct is < 0 or > 100)
        {
            return string.Empty;
        }

        // Critical first, unconditionally (review): the Charging flag does
        // not prove net charging under a weak adapter, and "(Charging)" is
        // already in the state text — the suffix is the only place urgency
        // can appear.
        if (pct <= CriticalPercent)
        {
            return " · критический заряд";
        }

        if (onAcPower && isCharging)
        {
            // At/near full the useful word is "full", not "charging".
            return pct >= FullPercent ? " · полный заряд" : " · заряжается";
        }

        if (onAcPower)
        {
            return pct >= FullPercent ? " · полный заряд" : string.Empty;
        }

        return pct <= LowPercent ? " · низкий заряд" : string.Empty;
    }
}

/// <summary>Free/total memory caption for the System card (SYS-5): "свободно
/// 12.3 GB из 31.5 GB". Empty when the total is unknown (0) so the caller
/// hides the line instead of showing a fabricated "0 из 0". Pure.</summary>
public static class MemoryFormatter
{
    public static string FormatFree(ulong usedBytes, ulong totalBytes)
    {
        if (totalBytes == 0)
        {
            return string.Empty;
        }

        ulong freeBytes = usedBytes <= totalBytes ? totalBytes - usedBytes : 0;
        return $"свободно {ByteFormatter.Format(freeBytes)} из {ByteFormatter.Format(totalBytes)}";
    }
}

/// <summary>Detail line naming the active network adapter (SYS-7), bound to
/// the same PDH instance the ↓/↑ rates are read from (NET-1): empty when
/// no instance has been probed yet, so the line stays hidden instead of
/// guessing. Overlong instance names (some VPN/VMware adapters) are
/// clamped with an ellipsis to keep the System card one line tall.</summary>
public static class NetworkAdapterFormatter
{
    private const int MaxNameLength = 48;

    public static string FormatDetailLine(string? instanceName)
    {
        if (string.IsNullOrWhiteSpace(instanceName))
        {
            return string.Empty;
        }

        string name = instanceName.Trim();
        if (name.Length > MaxNameLength)
        {
            name = name[..(MaxNameLength - 1)] + "…";
        }

        return $"Адаптер: {name}";
    }
}

/// <summary>
/// SYS-10: detail-line formatter for the GPU adapter name that owns the
/// busiest engine (resolved via DXGI by LUID in the shell). Mirrors
/// <see cref="NetworkAdapterFormatter"/>: "Видеокарта: {name}", clamped so
/// a verbose driver string cannot stretch the card.
/// </summary>
public static class GpuAdapterFormatter
{
    private const int MaxNameLength = 48;

    public static string FormatDetailLine(string? adapterName, ulong? dedicatedVideoMemoryBytes = null)
    {
        if (string.IsNullOrWhiteSpace(adapterName))
        {
            return string.Empty;
        }

        string name = adapterName.Trim();
        if (name.Length > MaxNameLength)
        {
            name = name[..(MaxNameLength - 1)] + "…";
        }

        // SYS-11: dedicated memory suffix only when the driver reported a
        // real amount — 0/null means unknown or shared-only (most iGPUs).
        string suffix = dedicatedVideoMemoryBytes is > 0
            ? $" · {ByteFormatter.Format(dedicatedVideoMemoryBytes.Value)}"
            : string.Empty;

        return $"Видеокарта: {name}{suffix}";
    }
}

/// <summary>One row of the "top processes" list (filled when available).</summary>
public sealed record ProcessInfo(string Name, double CpuPercent, ulong WorkingSetBytes);

/// <summary>
/// Top-CPU line for the System card (SYS-9): the busiest user process by
/// sampled CPU% ("Топ по CPU: chrome 12%"). Kernel/idle pseudo-processes
/// are excluded (they would always win and say nothing); below
/// <see cref="MinPercent"/> the line stays empty rather than naming a
/// process that is doing essentially nothing. Pure picker + formatter.
/// </summary>
public static class TopCpuFormatter
{
    public const double MinPercent = 1.0;

    private static readonly HashSet<string> ExcludedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "idle", "system", "registry", "memory compression", "secure system", "system interrupts",
    };

    /// <summary>True for kernel pseudo-processes that must never be named
    /// top-CPU. The monitor applies this BEFORE its argmax (SYS-9 review):
    /// filtering only afterwards would let an excluded winner mask the
    /// real runner-up and blank the line.</summary>
    public static bool IsExcluded(string? name) =>
        !string.IsNullOrWhiteSpace(name) && ExcludedNames.Contains(name.Trim());

    public static ProcessInfo? PickTopCpu(IReadOnlyList<ProcessInfo>? processes)
    {
        if (processes is null || processes.Count == 0)
        {
            return null;
        }

        return processes
            .Where(p => p is not null
                        && !string.IsNullOrWhiteSpace(p.Name)
                        && !IsExcluded(p.Name)
                        && double.IsFinite(p.CpuPercent)
                        && p.CpuPercent >= MinPercent)
            .OrderByDescending(p => p.CpuPercent)
            .ThenByDescending(p => p.WorkingSetBytes)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    /// <summary>Single-candidate convenience used by the shell: applies the
    /// same exclusion/threshold rules so a raw monitor value can never
    /// leak an excluded or sub-threshold name onto the card.</summary>
    public static string FormatTopCpuLine(ProcessInfo? top)
    {
        var picked = PickTopCpu(top is null ? null : new[] { top });
        return picked is null ? string.Empty : $"Топ по CPU: {picked.Name} {picked.CpuPercent:0}%";
    }
}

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

/// <summary>
/// Compact Russian uptime text for the System card (SYS-3): days and hours
/// ("3 д 4 ч"), hours/minutes under a day ("5 ч 12 мин"), minutes under an
/// hour. Zero/negative spans yield "" so the caller can hide the line
/// instead of showing a fabricated "0". Separate from
/// ForegroundLabel.FormatDuration (GAM-2): different granularity and
/// different empty semantics (uptime seconds are meaningful here).
/// </summary>
public static class DurationFormatter
{
    public static string Format(TimeSpan duration)
    {
        if (duration < TimeSpan.FromSeconds(1))
        {
            return string.Empty;
        }

        long totalMinutes = (long)duration.TotalMinutes;
        if (totalMinutes < 1)
        {
            return $"{(long)duration.TotalSeconds} сек";
        }

        long days = totalMinutes / (60 * 24);
        long hours = totalMinutes / 60 % 24;
        long minutes = totalMinutes % 60;
        if (days > 0)
        {
            return minutes > 0
                ? $"{days} д {hours} ч {minutes} мин"
                : $"{days} д {hours} ч";
        }

        if (hours > 0)
        {
            return minutes > 0 ? $"{hours} ч {minutes} мин" : $"{hours} ч";
        }

        return $"{minutes} мин";
    }
}
