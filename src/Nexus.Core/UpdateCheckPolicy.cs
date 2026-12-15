namespace Nexus.Core;

/// <summary>
/// When the silent startup update check (UPD-2) is due. Pure decision over
/// the persisted state: auto-check must be enabled, must not already be
/// running, and the last completed check must be at least
/// <see cref="Interval"/> old. A last-check timestamp in the future (clock
/// moved backwards) is treated as "just checked" so a skewed clock cannot
/// hammer the update server on every launch; a missing/unparseable one
/// counts as never checked, hence due. Actual downloading/staging stays
/// polite: the startup path only announces a newer version — applying is
/// always the explicit button on the Updates page.
/// </summary>
public static class UpdateCheckPolicy
{
    public static readonly TimeSpan Interval = TimeSpan.FromDays(3);

    public static bool IsDue(bool autoCheckEnabled, bool checkInProgress, long lastCheckUnixSeconds, DateTimeOffset now)
    {
        if (!autoCheckEnabled || checkInProgress)
        {
            return false;
        }

        if (lastCheckUnixSeconds <= 0)
        {
            return true; // never checked (or persisted garbage sanitized to 0)
        }

        DateTimeOffset last;
        try
        {
            last = DateTimeOffset.FromUnixTimeSeconds(lastCheckUnixSeconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return true; // unrepresentable timestamp: treat as never checked
        }

        if (now < last)
        {
            return false; // clock skew: assume just checked
        }

        return now - last >= Interval;
    }

    /// <summary>Stamps a check attempt as the new last-check time. Failed
    /// attempts count too — retrying on the next launch three days later
    /// is fine, hammering hourly is not.</summary>
    public static long Stamp(DateTimeOffset now) => now.ToUnixTimeSeconds();
}
