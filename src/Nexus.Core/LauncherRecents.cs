namespace Nexus.Core;

/// <summary>One recently launched app: launch counter + last-launch stamp
/// (unix seconds). Persisted inside settings (WRK-3-style plain data).</summary>
public sealed record LauncherRecent(string Id, int LaunchCount, long LastLaunchedUnixSeconds);

/// <summary>
/// Recent-launch tracking for the launcher (LAU-2), kept separate from
/// explicit pins: every successful launch records here, while pins stay a
/// deliberate user choice. Ranking for the empty-query landing list:
/// pinned first (caller merges), then recents by score = launch count
/// (capped) weighted by recency decay — an app launched 5× yesterday
/// outranks one launched once just now, but a month-old favorite sinks
/// below this week's regulars. Pure: inputs are plain lists, the clock is
/// passed in.
/// </summary>
public static class LauncherRecents
{
    public const int MaxTracked = 8;

    /// <summary>Weight of one launch in the score (before recency decay).</summary>
    public const int CountWeight = 10;

    /// <summary>Score halves every this many days since the last launch.</summary>
    public const double HalfLifeDays = 14.0;

    /// <summary>Upper bound for a persisted counter (sanitize).</summary>
    public const int MaxLaunchCount = 100_000;

    /// <summary>Records one launch: existing entry gets +1 and a fresh
    /// stamp; the list is then re-ranked and capped at
    /// <see cref="MaxTracked"/> by score — with the just-launched entry
    /// EXEMPT from eviction (review fix: a first-ever launch scores below
    /// eight hot incumbents and would otherwise evict itself on every
    /// launch, never accumulating history).</summary>
    public static IReadOnlyList<LauncherRecent> Record(
        IReadOnlyList<LauncherRecent>? current, string id, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return Sanitize(current);
        }

        long stamp = now.ToUnixTimeSeconds();
        var next = new List<LauncherRecent>();
        bool found = false;
        foreach (var entry in Sanitize(current))
        {
            if (!found && string.Equals(entry.Id, id, StringComparison.Ordinal))
            {
                next.Add(entry with
                {
                    LaunchCount = Math.Min(entry.LaunchCount + 1, MaxLaunchCount),
                    LastLaunchedUnixSeconds = stamp,
                });
                found = true;
            }
            else
            {
                next.Add(entry);
            }
        }

        if (!found)
        {
            next.Add(new LauncherRecent(id.Trim(), 1, stamp));
        }

        var ranked = Rank(next, now).Take(MaxTracked).ToList();
        string freshId = id.Trim();
        if (!found && ranked.All(r => !string.Equals(r.Id, freshId, StringComparison.Ordinal)))
        {
            // The just-launched entry evicted itself (score below eight hot
            // incumbents): displace the weakest survivor so launches always
            // leave a trace (review fix; the list may hold a stale entry the
            // user hasn't touched in weeks in its place otherwise).
            var fresh = next.First(r => string.Equals(r.Id, freshId, StringComparison.Ordinal));
            if (ranked.Count > 0)
            {
                ranked[^1] = fresh;
            }
            else
            {
                ranked.Add(fresh);
            }
        }

        return ranked;
    }

    /// <summary>Recent-first ordering for the empty-query list.</summary>
    public static IReadOnlyList<LauncherRecent> Rank(IReadOnlyList<LauncherRecent>? recents, DateTimeOffset now) =>
        Sanitize(recents)
            .OrderByDescending(r => Score(r, now))
            .ThenByDescending(r => r.LastLaunchedUnixSeconds)
            .ThenBy(r => r.Id, StringComparer.Ordinal)
            .ToList();

    /// <summary>Frequency×recency score; 0 for stale/garbage entries
    /// (future stamps from clock skew count as "just launched").</summary>
    public static double Score(LauncherRecent recent, DateTimeOffset now)
    {
        if (recent.LaunchCount <= 0)
        {
            return 0;
        }

        double ageDays = (now.ToUnixTimeSeconds() - recent.LastLaunchedUnixSeconds) / 86400.0;
        if (ageDays < 0)
        {
            ageDays = 0; // clock skew: treat as just launched
        }

        double decay = Math.Pow(0.5, ageDays / HalfLifeDays);
        return recent.LaunchCount * CountWeight * decay;
    }

    /// <summary>Search-score bonus for a tracked app: a small nudge by
    /// capped count so frequent apps win ties without crossing textual
    /// match classes (prefix 1000 / word 700 / acronym 500) for realistic
    /// name lengths. The lower clamp guards unsanitized negative counts.</summary>
    public static int SearchBonus(LauncherRecent? recent) =>
        recent is null ? 0 : Math.Clamp(recent.LaunchCount, 0, 10) * 5;

    /// <summary>Drops blank ids, clamps counters/stamps, dedups by id
    /// keeping the stronger entry (higher count, then newer stamp).</summary>
    public static IReadOnlyList<LauncherRecent> Sanitize(IReadOnlyList<LauncherRecent>? recents)
    {
        if (recents is null || recents.Count == 0)
        {
            return Array.Empty<LauncherRecent>();
        }

        var byId = new Dictionary<string, LauncherRecent>(StringComparer.Ordinal);
        foreach (var entry in recents)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Id))
            {
                continue;
            }

            if (entry.LaunchCount <= 0)
            {
                continue; // never launched: not a recent (review fix)
            }

            var clean = new LauncherRecent(
                entry.Id.Trim(),
                Math.Min(entry.LaunchCount, MaxLaunchCount),
                Math.Clamp(entry.LastLaunchedUnixSeconds, 0, 4102444800L));
            if (!byId.TryGetValue(clean.Id, out var existing)
                || clean.LaunchCount > existing.LaunchCount
                || (clean.LaunchCount == existing.LaunchCount
                    && clean.LastLaunchedUnixSeconds > existing.LastLaunchedUnixSeconds))
            {
                byId[clean.Id] = clean;
            }
        }

        return byId.Values.ToList();
    }
}
