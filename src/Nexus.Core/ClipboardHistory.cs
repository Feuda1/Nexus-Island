namespace Nexus.Core;

/// <summary>One clipboard entry (text only in v1; images are planned, see BACKLOG).</summary>
public sealed class ClipboardEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Text { get; set; } = string.Empty;
    public DateTimeOffset CapturedAt { get; set; } = DateTimeOffset.Now;
    public bool IsPinned { get; set; }
}

/// <summary>
/// Bounded, de-duplicated clipboard history. Pure logic: the shell owns the
/// actual Win32 clipboard polling and persistence.
/// Rules: newest first; re-copying existing text moves it to the top;
/// pinned entries are exempt from the cap and from retention pruning.
/// </summary>
public sealed class ClipboardHistory
{
    public const int MaxUnpinnedEntries = 50;
    public const int MaxTextLength = 100_000;

    private readonly List<ClipboardEntry> _entries = new();

    public IReadOnlyList<ClipboardEntry> Entries => _entries;

    /// <returns>true when the history changed visibly (new or moved entry).</returns>
    public bool Add(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxTextLength)
        {
            return false;
        }

        var existing = _entries.FirstOrDefault(e => e.Text == text);
        if (existing is not null)
        {
            _entries.Remove(existing);
            existing.CapturedAt = DateTimeOffset.Now;
            _entries.Insert(0, existing);
            return false; // already on top or silently re-ordered
        }

        _entries.Insert(0, new ClipboardEntry { Text = text });
        Trim();
        return true;
    }

    public void TogglePin(Guid id)
    {
        var entry = _entries.FirstOrDefault(e => e.Id == id);
        if (entry is not null)
        {
            entry.IsPinned = !entry.IsPinned;
        }
    }

    public void Remove(Guid id) => _entries.RemoveAll(e => e.Id == id);

    public void ClearUnpinned() => _entries.RemoveAll(e => !e.IsPinned);

    /// <summary>Drops unpinned entries older than <paramref name="now"/> minus retention.</summary>
    public int PruneOlderThan(DateTimeOffset now, int retentionDays)
    {
        var cutoff = now.AddDays(-Math.Max(1, retentionDays));
        return _entries.RemoveAll(e => !e.IsPinned && e.CapturedAt < cutoff);
    }

    /// <summary>Loads persisted entries, applying the same cap rules.</summary>
    public void Restore(IEnumerable<ClipboardEntry> entries)
    {
        _entries.Clear();
        foreach (var entry in entries.OrderByDescending(e => e.CapturedAt))
        {
            if (!string.IsNullOrWhiteSpace(entry.Text) && entry.Text.Length <= MaxTextLength
                && _entries.All(e => e.Text != entry.Text))
            {
                _entries.Add(entry);
            }
        }

        Trim();
    }

    private void Trim()
    {
        int unpinned = _entries.Count(e => !e.IsPinned);
        for (int i = _entries.Count - 1; i >= 0 && unpinned > MaxUnpinnedEntries; i--)
        {
            if (!_entries[i].IsPinned)
            {
                _entries.RemoveAt(i);
                unpinned--;
            }
        }
    }
}
