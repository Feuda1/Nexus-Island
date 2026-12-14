namespace Nexus.Core;

/// <summary>
/// Picks the network interface that actually carries traffic (NET-1 / KI-5).
/// Pure logic over (instance name, activity) pairs so it is unit-testable
/// without PerformanceCounter. Virtual adapters (VPN tunnels, Hyper-V,
/// loopback...) get a 0.5x activity penalty — enough to prefer a real NIC
/// at equal load, never enough to ignore a tunnel that carries all traffic.
/// Ties break deterministically by ordinal name.
/// </summary>
public static class NetworkInstanceSelector
{
    private static readonly string[] VirtualMarkers =
    {
        "loopback", "virtual", "hyper-v", "vmware", "virtualbox",
        "tailscale", "zerotier", "tap", "tun", "docker", "wsl",
    };

    public static bool IsVirtualPenalty(string instanceName)
    {
        foreach (string marker in VirtualMarkers)
        {
            if (instanceName.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static double EffectiveScore(string instanceName, double activityBytesPerSecond)
    {
        double activity = Math.Max(0, activityBytesPerSecond);
        return IsVirtualPenalty(instanceName) ? activity * 0.5 : activity;
    }

    /// <returns>The winning instance name, or null when no candidates exist.</returns>
    public static string? PickActive(IReadOnlyList<(string Name, double ActivityBytesPerSecond)> candidates)
    {
        string? best = null;
        double bestScore = double.NegativeInfinity;
        foreach (var (name, activity) in candidates)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            double score = EffectiveScore(name, activity);
            if (score > bestScore
                || (score == bestScore && best is not null && string.CompareOrdinal(name, best) < 0))
            {
                best = name;
                bestScore = score;
            }
        }

        return best;
    }
}
