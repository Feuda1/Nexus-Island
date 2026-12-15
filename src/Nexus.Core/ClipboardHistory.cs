namespace Nexus.Core;

/// <summary>Format of a clipboard entry.</summary>
public enum ClipboardEntryKind
{
    Text,
    Image,
}

/// <summary>Outcome of adding to clipboard history (shell persists on Added/Moved).</summary>
public enum ClipboardAddResult
{
    Added,
    Moved,
    Unchanged,
    Rejected,
}

/// <summary>
/// One clipboard entry. Text entries carry <see cref="Text"/>; image entries
/// carry PNG bytes in <see cref="ImagePng"/> and a content hash for dedup.
/// </summary>
public sealed class ClipboardEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public ClipboardEntryKind Kind { get; set; } = ClipboardEntryKind.Text;
    public string Text { get; set; } = string.Empty;
    public byte[]? ImagePng { get; set; }

    /// <summary>Stable content identity for dedup (text hash or image hash), set by the shell.</summary>
    public string? ContentHash { get; set; }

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
    public const int MaxUnpinnedImages = 20;
    public const int MaxImageBytes = 4 * 1024 * 1024;

    private readonly List<ClipboardEntry> _entries = new();

    public IReadOnlyList<ClipboardEntry> Entries => _entries;

    /// <summary>Display order for the clipboard page (CLIP-4): pinned entries
    /// first (newest first within each group — OrderByDescending is stable,
    /// so storage order is preserved inside the groups). The underlying
    /// _entries/storage order is untouched; persistence keeps working.</summary>
    public IReadOnlyList<ClipboardEntry> DisplayOrder =>
        _entries.OrderByDescending(e => e.IsPinned).ToList();

    public ClipboardAddResult Add(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxTextLength)
        {
            return ClipboardAddResult.Rejected;
        }

        var existing = _entries.FirstOrDefault(e => e.Kind == ClipboardEntryKind.Text && e.Text == text);
        if (existing is not null)
        {
            _entries.Remove(existing);
            existing.CapturedAt = DateTimeOffset.Now;
            _entries.Insert(0, existing);
            return ClipboardAddResult.Moved;
        }

        _entries.Insert(0, new ClipboardEntry { Text = text });
        Trim();
        return ClipboardAddResult.Added;
    }

    public ClipboardAddResult AddImage(byte[]? png, string? contentHash)
    {
        if (png is null || png.Length == 0 || png.Length > MaxImageBytes
            || string.IsNullOrWhiteSpace(contentHash))
        {
            return ClipboardAddResult.Rejected;
        }

        var existing = _entries.FirstOrDefault(e =>
            e.Kind == ClipboardEntryKind.Image && e.ContentHash == contentHash);
        if (existing is not null)
        {
            _entries.Remove(existing);
            existing.CapturedAt = DateTimeOffset.Now;
            _entries.Insert(0, existing);
            return ClipboardAddResult.Moved;
        }

        _entries.Insert(0, new ClipboardEntry
        {
            Kind = ClipboardEntryKind.Image,
            ImagePng = png,
            ContentHash = contentHash,
        });
        Trim();
        return ClipboardAddResult.Added;
    }

    /// <summary>
    /// Entries matching a search query (CLIP-3): case-insensitive substring of
    /// the text for text entries; image entries match the "image"/"изображ"
    /// label (they have no text). Null/blank query returns every entry.
    /// Order is the CLIP-4 display order (pinned first, newest within each
    /// group); history itself is not mutated.
    /// </summary>
    public IReadOnlyList<ClipboardEntry> Filter(string? query)
    {
        IReadOnlyList<ClipboardEntry> ordered = DisplayOrder;
        if (string.IsNullOrWhiteSpace(query))
        {
            return ordered;
        }

        string needle = query.Trim();
        return ordered.Where(entry => entry.Kind == ClipboardEntryKind.Image
            ? ImageLabelMatches(needle)
            : entry.Text.Contains(needle, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>Bidirectional label match so live typing works from the first
    /// character ("изоб", "ima") and a full phrase containing the label
    /// ("my image cat") also matches.</summary>
    private static bool ImageLabelMatches(string needle) =>
        "image".Contains(needle, StringComparison.OrdinalIgnoreCase)
        || "изображение".Contains(needle, StringComparison.OrdinalIgnoreCase)
        || needle.Contains("image", StringComparison.OrdinalIgnoreCase)
        || needle.Contains("изображ", StringComparison.OrdinalIgnoreCase);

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
            if (entry.Kind == ClipboardEntryKind.Image)
            {
                if (entry.ImagePng is { Length: > 0 } png && png.Length <= MaxImageBytes
                    && !string.IsNullOrWhiteSpace(entry.ContentHash)
                    && _entries.All(e => e.Kind != ClipboardEntryKind.Image || e.ContentHash != entry.ContentHash))
                {
                    _entries.Add(entry);
                }
            }
            else if (!string.IsNullOrWhiteSpace(entry.Text) && entry.Text.Length <= MaxTextLength
                && _entries.All(e => e.Kind != ClipboardEntryKind.Text || e.Text != entry.Text))
            {
                _entries.Add(entry);
            }
        }

        Trim();
    }

    private void Trim()
    {
        TrimKind(ClipboardEntryKind.Text, MaxUnpinnedEntries);
        TrimKind(ClipboardEntryKind.Image, MaxUnpinnedImages);
    }

    private void TrimKind(ClipboardEntryKind kind, int cap)
    {
        int unpinned = _entries.Count(e => e.Kind == kind && !e.IsPinned);
        for (int i = _entries.Count - 1; i >= 0 && unpinned > cap; i--)
        {
            if (_entries[i].Kind == kind && !_entries[i].IsPinned)
            {
                _entries.RemoveAt(i);
                unpinned--;
            }
        }
    }
}

/// <summary>
/// CLIP-10: storage-usage line for the Clipboard card
/// ("Хранилище: 12.4 MB · 200 записей"). Pure over the shell-supplied
/// numbers (SQL SUM over the table — blob bytes included); empty when
/// there is nothing to report (no entries), so the line hides instead of
/// showing a meaningless "0 B".
/// </summary>
public static class ClipboardStorageFormatter
{
    public static string FormatLine(ulong totalBytes, int entryCount)
    {
        if (entryCount <= 0)
        {
            return string.Empty;
        }

        string size = ByteFormatter.Format(totalBytes);
        return $"Хранилище: {size} · {entryCount} {Plural(entryCount, "запись", "записи", "записей")}";
    }

    private static string Plural(long n, string one, string few, string many)
    {
        long mod10 = n % 10;
        long mod100 = n % 100;
        if (mod10 == 1 && mod100 != 11)
        {
            return one;
        }

        if (mod10 is >= 2 and <= 4 && mod100 is not (>= 12 and <= 14))
        {
            return few;
        }

        return many;
    }
}
