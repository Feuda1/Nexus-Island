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
        int maxResults = 8)
    {
        pinnedIds ??= Array.Empty<string>();
        return items
            .Select(i => (Item: i, Score: Score(query, i.Name), Pinned: pinnedIds.Contains(i.Id)))
            .Where(x => x.Score >= 0)
            .OrderByDescending(x => x.Pinned)
            .ThenByDescending(x => x.Score)
            .Take(maxResults)
            .Select(x => x.Item)
            .ToList();
    }
}
