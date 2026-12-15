namespace Nexus.Core;

/// <summary>A launchable application discovered by the Launcher module.</summary>
public sealed record LaunchItem(string Id, string Name, string Target, string? Arguments = null);

/// <summary>
/// Deterministic ranking for launcher search: prefix match beats substring,
/// word-boundary matches beat inner matches, shorter names win ties.
/// Pinned items always sort above unpinned ones at equal score.
/// </summary>
public static class LauncherSearch
{
    public static int Score(string query, string name)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return 0;
        }

        query = query.Trim().ToLowerInvariant();
        name = name.ToLowerInvariant();

        if (name.StartsWith(query, StringComparison.Ordinal))
        {
            return 1000 - name.Length;
        }

        if (name.Contains(query, StringComparison.Ordinal))
        {
            int index = name.IndexOf(query, StringComparison.Ordinal);
            bool wordBoundary = index == 0 || !char.IsLetterOrDigit(name[index - 1]);
            return (wordBoundary ? 700 : 400) - index - name.Length;
        }

        // Acronym match: "vs" -> "Visual Studio"
        var initials = new string(name.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w[0]).ToArray());
        if (initials.StartsWith(query, StringComparison.Ordinal))
        {
            return 500 - name.Length;
        }

        // Every query token present somewhere is a weak match.
        string[] tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.All(t => name.Contains(t, StringComparison.Ordinal)))
        {
            return 200 - name.Length;
        }

        return -1;
    }

    public static IReadOnlyList<LaunchItem> Search(
        string query,
        IEnumerable<LaunchItem> items,
        IReadOnlyCollection<string>? pinnedIds,
        int maxResults = 8) =>
        Search(query, items, pinnedIds, recents: null, now: null, maxResults);

    /// <summary>
    /// Search with launch history (LAU-2). Empty query: pinned first, then
    /// recents by frequency×recency score, then the rest by name — the
    /// landing list. Non-empty query: textual score plus a small recency
    /// bonus (capped so it cannot cross match-class boundaries for realistic name lengths), pinned
    /// still absolute first. Without recents this is the classic ranking.
    /// </summary>
    public static IReadOnlyList<LaunchItem> Search(
        string query,
        IEnumerable<LaunchItem> items,
        IReadOnlyCollection<string>? pinnedIds,
        IReadOnlyList<LauncherRecent>? recents,
        DateTimeOffset? now,
        int maxResults = 8)
    {
        pinnedIds ??= Array.Empty<string>();
        var byId = new Dictionary<string, LaunchItem>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            byId.TryAdd(item.Id, item);
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            var result = new List<LaunchItem>(maxResults);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string id in pinnedIds)
            {
                if (result.Count >= maxResults)
                {
                    break; // cap applies to the pinned phase too (review fix)
                }

                if (byId.TryGetValue(id, out var pinned) && seen.Add(id))
                {
                    result.Add(pinned);
                }
            }

            if (result.Count < maxResults && recents is { Count: > 0 })
            {
                foreach (var recent in LauncherRecents.Rank(recents, now ?? DateTimeOffset.Now))
                {
                    if (result.Count >= maxResults)
                    {
                        break;
                    }

                    if (byId.TryGetValue(recent.Id, out var item) && seen.Add(recent.Id))
                    {
                        result.Add(item);
                    }
                }
            }

            if (result.Count < maxResults)
            {
                foreach (var item in byId.Values
                             .Where(i => !seen.Contains(i.Id))
                             .OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
                             .ThenBy(i => i.Id, StringComparer.Ordinal))
                {
                    if (result.Count >= maxResults)
                    {
                        break;
                    }

                    result.Add(item);
                }
            }

            return result;
        }

        var recentById = new Dictionary<string, LauncherRecent>(StringComparer.Ordinal);
        if (recents is not null)
        {
            foreach (var recent in LauncherRecents.Sanitize(recents))
            {
                recentById[recent.Id] = recent;
            }
        }

        // Filter on the TEXTUAL score first: the recency bonus must never
        // resurrect a non-matching item (-1 + bonus would pass a naive >= 0).
        return byId.Values
            .Select(i => (Item: i, TextScore: Score(query, i.Name), Pinned: pinnedIds.Contains(i.Id)))
            .Where(x => x.TextScore >= 0)
            .Select(x => (
                x.Item,
                Score: x.TextScore
                    + (recentById.TryGetValue(x.Item.Id, out var r) ? LauncherRecents.SearchBonus(r) : 0),
                x.Pinned))
            .OrderByDescending(x => x.Pinned)
            .ThenByDescending(x => x.Score)
            .Take(maxResults)
            .Select(x => x.Item)
            .ToList();
    }
}
