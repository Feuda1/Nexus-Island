using System.Text.Json;
using Nexus.Core;
using NexusIsland.Platform;
using Xunit;

namespace Nexus.Tests;

/// <summary>DB-1 review coverage: roundtrip, JSON migration, corrupt-DB quarantine.</summary>
public sealed class SqliteStorageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nexus-tests-" + Guid.NewGuid().ToString("N"));

    public SqliteStorageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* temp cleanup best-effort */ }
    }

    private SqliteStorage NewStorage() => new(_root);

    [Fact]
    public void Roundtrip_PreservesEntriesVerbatim()
    {
        var storage = NewStorage();
        var at = new DateTimeOffset(2026, 12, 14, 10, 30, 0, TimeSpan.FromHours(3));
        var entries = new[]
        {
            new ClipboardEntry { Text = "hello", CapturedAt = at, IsPinned = true },
            new ClipboardEntry { Text = "world 'quote' ; DROP TABLE x;", CapturedAt = at.AddMinutes(-5) },
        };

        Assert.True(storage.SaveClipboard(entries));
        var loaded = storage.LoadClipboard();

        Assert.Equal(2, loaded.Count);
        Assert.Equal("hello", loaded[0].Text); // newest first
        Assert.Equal(entries[0].Id, loaded[0].Id);
        Assert.Equal(at, loaded[0].CapturedAt);
        Assert.True(loaded[0].IsPinned);
        Assert.Equal(entries[1].Text, loaded[1].Text); // parameterized: injection-looking text is inert
    }

    [Fact]
    public void StorageSize_SumsTextAndBlobBytes()
    {
        // CLIP-10: aggregate = LENGTH(CAST(text AS BLOB)) + LENGTH(image_png) over all rows.
        var storage = NewStorage();
        var at = new DateTimeOffset(2026, 12, 14, 10, 30, 0, TimeSpan.FromHours(3));

        Assert.Equal((0UL, 0), storage.GetClipboardStorage()); // empty DB

        var entries = new[]
        {
            new ClipboardEntry { Text = "hello", CapturedAt = at },                       // 5 bytes
            new ClipboardEntry { Text = "привет", CapturedAt = at.AddMinutes(-1) },     // 6 chars → 12 UTF-8 bytes in SQLite LENGTH
            new ClipboardEntry
            {
                Kind = ClipboardEntryKind.Image, Text = string.Empty, CapturedAt = at.AddMinutes(-2),
                ImagePng = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 },                 // 10 blob bytes
            },
        };
        Assert.True(storage.SaveClipboard(entries));

        var (bytes, count) = storage.GetClipboardStorage();
        Assert.Equal(3, count);
        Assert.Equal(5UL + 12UL + 10UL, bytes);
    }

    [Fact]
    public void DeleteNotification_RemovesExactlyOneRow()
    {
        // NOTIF-7: single-row delete by stored triple; duplicates lose one copy.
        var storage = NewStorage();
        var at = new DateTimeOffset(2026, 12, 14, 10, 30, 0, TimeSpan.FromHours(3));
        var a = new IslandNotification("A", "first", NotificationPriority.Normal, at);
        var b = new IslandNotification("B", "second", NotificationPriority.High, at.AddMinutes(-1));
        var aDup = new IslandNotification("A", "first", NotificationPriority.Normal, at); // exact re-append

        Assert.True(storage.AppendNotification(a));
        Assert.True(storage.AppendNotification(b));
        Assert.True(storage.AppendNotification(aDup));
        Assert.Equal(3, storage.LoadNotifications().Count);

        Assert.True(storage.DeleteNotification(a));
        var after = storage.LoadNotifications();
        Assert.Equal(2, after.Count);
        Assert.Contains(after, n => n.Title == "A"); // one duplicate survives
        Assert.Contains(after, n => n.Title == "B");

        Assert.True(storage.DeleteNotification(b));
        Assert.Single(storage.LoadNotifications());
    }

    [Fact]
    public void DeleteNotification_LoadedInstanceRoundTrips()
    {
        // NOTIF-7 main path (review): append → LoadNotifications reloads the
        // row (created_at parsed back) → delete the LOADED instance must
        // still match the stored triple byte-for-byte ("O" re-serialization).
        var storage = NewStorage();
        var at = new DateTimeOffset(2026, 12, 14, 10, 30, 0, TimeSpan.FromHours(3))
            .AddTicks(1234567); // fractional ticks stress the "O" round-trip
        var item = new IslandNotification("RT", "round trip", NotificationPriority.High, at);
        Assert.True(storage.AppendNotification(item));

        var loaded = Assert.Single(storage.LoadNotifications());
        Assert.True(storage.DeleteNotification(loaded));
        Assert.Empty(storage.LoadNotifications());
    }

    [Fact]
    public void DeleteNotification_NeverPersisted_IsCommittedNoOp()
    {
        // Transient welcome-style items were never appended: zero rows
        // matched, but the desired end state holds — success, no throw.
        var storage = NewStorage();
        var ghost = new IslandNotification("ghost", "never saved", NotificationPriority.Low,
            new DateTimeOffset(2026, 12, 14, 10, 30, 0, TimeSpan.FromHours(3)));
        Assert.True(storage.DeleteNotification(ghost));
        Assert.Empty(storage.LoadNotifications());
    }

    [Fact]
    public void Migration_FromLegacyJson_KeepsTimestampedBackup()
    {
        var legacy = new[]
        {
            new ClipboardEntry { Text = "legacy one", CapturedAt = DateTimeOffset.Now.AddMinutes(-10) },
            new ClipboardEntry { Text = "legacy two", CapturedAt = DateTimeOffset.Now },
        };
        File.WriteAllText(Path.Combine(_root, "clipboard.json"), JsonSerializer.Serialize(legacy));

        var storage = NewStorage();
        var loaded = storage.LoadClipboard();

        Assert.Equal(2, loaded.Count);
        // Migration returns entries in JSON file order; ClipboardHistory.Restore sorts newest-first for UI.
        Assert.Contains(loaded, e => e.Text == "legacy one");
        Assert.Contains(loaded, e => e.Text == "legacy two");
        Assert.False(File.Exists(Path.Combine(_root, "clipboard.json")));
        Assert.Single(Directory.GetFiles(_root, "clipboard.json.migrated-*.bak"));

        // Second load reads from DB, not JSON.
        Assert.Equal(2, storage.LoadClipboard().Count);
    }

    [Fact]
    public void CorruptDb_IsQuarantinedAndRecreated()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(Path.Combine(_root, "nexus.db"), new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 1, 2, 3 });

        var storage = NewStorage();
        Assert.Empty(storage.LoadClipboard()); // quarantined + recreated, no throw

        Assert.NotEmpty(Directory.GetFiles(_root, "nexus.db.corrupt-*.bak*"));
        Assert.True(storage.SaveClipboard(new[] { new ClipboardEntry { Text = "after" } }));
        Assert.Single(storage.LoadClipboard());
    }

    [Fact]
    public void Upsert_UpdatesPinAndPrunesRemoved()
    {
        var storage = NewStorage();
        var a = new ClipboardEntry { Text = "a" };
        var b = new ClipboardEntry { Text = "b" };
        Assert.True(storage.SaveClipboard(new[] { a, b }));

        a.IsPinned = true;
        Assert.True(storage.UpsertClipboard(new[] { a })); // b removed, a updated

        var loaded = storage.LoadClipboard();
        var only = Assert.Single(loaded);
        Assert.Equal(a.Id, only.Id);
        Assert.True(only.IsPinned);
    }

    [Fact]
    public void Notifications_RoundtripAndTrim()
    {
        var storage = NewStorage();
        Assert.True(storage.AppendNotification(new IslandNotification(
            "T", "B", NotificationPriority.High, DateTimeOffset.Now)));

        var loaded = storage.LoadNotifications();
        var item = Assert.Single(loaded);
        Assert.Equal("T", item.Title);
        Assert.Equal(NotificationPriority.High, item.Priority);
    }

    [Fact]
    public void Notifications_Clear_RemovesAllPersisted()
    {
        var storage = NewStorage();
        var now = DateTimeOffset.Now;
        Assert.True(storage.AppendNotification(new IslandNotification("A", "a", NotificationPriority.Low, now)));
        Assert.True(storage.AppendNotification(new IslandNotification("B", "b", NotificationPriority.High, now)));
        Assert.Equal(2, storage.LoadNotifications().Count);

        Assert.True(storage.ClearNotifications());
        Assert.Empty(storage.LoadNotifications());

        // Clearing again is a no-op success; new appends still work afterwards.
        Assert.True(storage.ClearNotifications());
        Assert.True(storage.AppendNotification(new IslandNotification("C", "c", NotificationPriority.Normal, now)));
        var item = Assert.Single(storage.LoadNotifications());
        Assert.Equal("C", item.Title);
    }

    [Fact]
    public void AiConversation_RoundtripChronologicalAndClear()
    {
        var storage = NewStorage();
        Assert.True(storage.AppendAiMessage("user", "привет"));
        Assert.True(storage.AppendAiMessage("assistant", "здравствуй"));
        Assert.True(storage.AppendAiMessage("USER", "ещё вопрос")); // role normalized

        var loaded = storage.LoadAiConversation();
        Assert.Equal(3, loaded.Count);
        Assert.Equal(("user", "привет"), loaded[0]);
        Assert.Equal(("assistant", "здравствуй"), loaded[1]);
        Assert.Equal(("user", "ещё вопрос"), loaded[2]);

        // Limit keeps the newest rows, still chronological.
        var last2 = storage.LoadAiConversation(limit: 2);
        Assert.Equal(2, last2.Count);
        Assert.Equal(("assistant", "здравствуй"), last2[0]);

        Assert.True(storage.ClearAiConversation());
        Assert.Empty(storage.LoadAiConversation());
    }

    [Fact]
    public void AiTurn_RoundtripAndBlankSideWritesNothing()
    {
        var storage = NewStorage();
        Assert.True(storage.AppendAiTurn("question", "answer"));

        // Blank assistant (empty completed stream) must not leave an orphan user row.
        Assert.False(storage.AppendAiTurn("orphan question", "  "));
        Assert.False(storage.AppendAiTurn("  ", "orphan answer"));

        var loaded = storage.LoadAiConversation();
        Assert.Equal(2, loaded.Count);
        Assert.Equal(("user", "question"), loaded[0]);
        Assert.Equal(("assistant", "answer"), loaded[1]);
    }

    [Fact]
    public void AiConversation_RejectsSystemRoleAndBlankContent()
    {
        var storage = NewStorage();
        Assert.False(storage.AppendAiMessage("system", "secret prompt"));
        Assert.False(storage.AppendAiMessage("user", "  "));
        Assert.False(storage.AppendAiMessage("user", null!));
        Assert.Empty(storage.LoadAiConversation());
    }
}
