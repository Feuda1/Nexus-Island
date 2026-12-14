using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;
using Nexus.Core;

namespace NexusIsland.Platform;

/// <summary>
/// SQLite persistence for clipboard history and notifications (DB-1).
/// Single local DB (nexus.db, WAL). Clipboard save is a full rewrite inside a
/// transaction (history is capped at ~200 rows). On first run, legacy
/// clipboard.json is migrated and renamed to a timestamped .migrated.bak —
/// but only after the copy is verified in the DB (no silent data loss).
/// Corrupt DB files are quarantined (nexus.db.corrupt-&lt;timestamp&gt;.bak) and recreated.
/// The storage root is injectable for integration tests (DB-1 review).
/// </summary>
internal sealed class SqliteStorage
{
    private readonly string _root;

    public SqliteStorage(string? root = null)
    {
        _root = root ?? AppPaths.Root;
    }

    public string DbPath => Path.Combine(_root, "nexus.db");
    private string LegacyClipboardPath => Path.Combine(_root, "clipboard.json");

    private string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = DbPath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        // Pooling would keep the native handle (and file lock) alive after Dispose,
        // which breaks corrupt-DB quarantine renames. Our call volume is low anyway.
        Pooling = false,
    }.ToString();

    /// <summary>Creates schema if needed. Cheap (IF NOT EXISTS) — safe to call per operation.</summary>
    public bool EnsureCreated()
    {
        try
        {
            return CreateSchemaOnce();
        }
        catch (Exception ex) when (IsCorruption(ex))
        {
            FileLogger.Write($"sqlite: database corrupt, quarantining ({ex.Message})");
            QuarantineCorruptDb();
            try
            {
                return CreateSchemaOnce();
            }
            catch (Exception retryEx)
            {
                FileLogger.Write($"sqlite re-init after quarantine failed: {retryEx.Message}");
                return false;
            }
        }
        catch (Exception ex)
        {
            FileLogger.Write($"sqlite init failed: {ex.Message}");
            return false;
        }
    }

    private bool CreateSchemaOnce()
    {
        Directory.CreateDirectory(_root);
        using var connection = Open();
        ProbeReadable(connection); // corrupt files often pass Open(); force a real read
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS clipboard_items (
                id TEXT PRIMARY KEY,
                text TEXT NOT NULL,
                captured_at TEXT NOT NULL,
                is_pinned INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS notifications (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                title TEXT NOT NULL,
                body TEXT NOT NULL,
                priority INTEGER NOT NULL DEFAULT 1,
                created_at TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
        return true;
    }

    private void QuarantineCorruptDb()
    {
        string stamp = DateTimeOffset.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            try
            {
                string src = DbPath + suffix;
                if (File.Exists(src))
                {
                    File.Move(src, $"{DbPath}.corrupt-{stamp}.bak{suffix}", overwrite: false);
                }
            }
            catch (Exception ex)
            {
                FileLogger.Write($"sqlite quarantine move failed for '{suffix}': {ex.Message}");
            }
        }
    }

    private static bool IsCorruption(Exception ex) =>
        ex.Message.Contains("not a database", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("database disk image is malformed", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("file is encrypted", StringComparison.OrdinalIgnoreCase);

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        // Never block the UI thread on a locked DB: fail fast, caller logs/retries later.
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=250; PRAGMA synchronous=NORMAL;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    /// <summary>
    /// SqliteConnection.Open() often does NOT throw for a corrupt file — the error
    /// surfaces on the first real statement. This probe forces a schema read so
    /// corruption is detected (and quarantined) at open/ensure time.
    /// </summary>
    private static bool ProbeReadable(SqliteConnection connection)
    {
        using var probe = connection.CreateCommand();
        probe.CommandText = "SELECT name FROM sqlite_master LIMIT 1";
        probe.ExecuteScalar();
        return true;
    }

    // ---------------------------------------------------------------- clipboard

    public List<ClipboardEntry> LoadClipboard()
    {
        if (!EnsureCreated()) return new List<ClipboardEntry>();

        var migrated = TryMigrateLegacyClipboardJson();
        if (migrated is not null)
        {
            return migrated;
        }

        var result = new List<ClipboardEntry>();
        try
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT id, text, captured_at, is_pinned FROM clipboard_items ORDER BY captured_at DESC";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (Guid.TryParse(reader.GetString(0), out var id)
                    && DateTimeOffset.TryParse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at))
                {
                    result.Add(new ClipboardEntry
                    {
                        Id = id,
                        Text = reader.GetString(1),
                        CapturedAt = at,
                        IsPinned = reader.GetInt32(3) != 0,
                    });
                }
            }
        }
        catch (Exception ex)
        {
            FileLogger.Write($"sqlite clipboard load failed: {ex.Message}");
        }

        return result;
    }

    /// <returns>true only when the transaction committed.</returns>
    public bool SaveClipboard(IEnumerable<ClipboardEntry> entries)
    {
        if (!EnsureCreated()) return false;
        try
        {
            var snapshot = entries.ToList();
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = "DELETE FROM clipboard_items";
                delete.ExecuteNonQuery();
            }

            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO clipboard_items(id, text, captured_at, is_pinned)
                VALUES($id, $text, $at, $pinned)
                """;
            insert.Parameters.AddWithValue("$id", string.Empty);
            insert.Parameters.AddWithValue("$text", string.Empty);
            insert.Parameters.AddWithValue("$at", string.Empty);
            insert.Parameters.AddWithValue("$pinned", 0);
            foreach (var entry in snapshot)
            {
                insert.Parameters["$id"].Value = entry.Id.ToString("D");
                insert.Parameters["$text"].Value = entry.Text;
                insert.Parameters["$at"].Value = entry.CapturedAt.ToString("O", CultureInfo.InvariantCulture);
                insert.Parameters["$pinned"].Value = entry.IsPinned ? 1 : 0;
                insert.ExecuteNonQuery();
            }

            transaction.Commit();
            return true;
        }
        catch (Exception ex)
        {
            FileLogger.Write($"sqlite clipboard save failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// One-time migration from the pre-SQLite JSON store. The legacy file is
    /// renamed to a timestamped .migrated.bak ONLY after the rows are verified
    /// present in the DB; on any failure the JSON stays in place for retry.
    /// </summary>
    private List<ClipboardEntry>? TryMigrateLegacyClipboardJson()
    {
        try
        {
            if (!File.Exists(LegacyClipboardPath)) return null;

            using var connection = Open();
            using var countCmd = connection.CreateCommand();
            countCmd.CommandText = "SELECT COUNT(*) FROM clipboard_items";
            long count = Convert.ToInt64(countCmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
            if (count > 0) return null; // DB already authoritative

            var legacy = new ClipboardStore(LegacyClipboardPath).Load();
            if (legacy.Count == 0) return null;

            if (!SaveClipboard(legacy))
            {
                FileLogger.Write("sqlite: migration save failed — legacy JSON kept in place for retry");
                return legacy; // in-memory usable this run; JSON untouched
            }

            // Verify before touching the legacy file.
            using var verify = Open();
            using var verifyCmd = verify.CreateCommand();
            verifyCmd.CommandText = "SELECT COUNT(*) FROM clipboard_items";
            long verified = Convert.ToInt64(verifyCmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
            if (verified < legacy.Count)
            {
                FileLogger.Write($"sqlite: migration verify failed ({verified}/{legacy.Count}) — legacy JSON kept");
                return legacy;
            }

            string stamp = DateTimeOffset.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            File.Move(LegacyClipboardPath, $"{LegacyClipboardPath}.migrated-{stamp}.bak", overwrite: false);
            FileLogger.Write($"sqlite: migrated and verified {legacy.Count} clipboard entries from JSON");
            return legacy;
        }
        catch (Exception ex)
        {
            FileLogger.Write($"sqlite clipboard migration failed: {ex.Message}");
            return null;
        }
    }

    // ---------------------------------------------------------------- notifications

    public List<IslandNotification> LoadNotifications(int limit = 30)
    {
        if (!EnsureCreated()) return new List<IslandNotification>();
        var result = new List<IslandNotification>();
        try
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT title, body, priority, created_at FROM notifications
                ORDER BY id DESC LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$limit", limit);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var priority = (NotificationPriority)reader.GetInt32(2);
                DateTimeOffset.TryParse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at);
                result.Add(new IslandNotification(
                    reader.GetString(0), reader.GetString(1), priority, at == default ? DateTimeOffset.Now : at));
            }
        }
        catch (Exception ex)
        {
            FileLogger.Write($"sqlite notifications load failed: {ex.Message}");
        }

        return result;
    }

    public bool AppendNotification(IslandNotification notification)
    {
        if (!EnsureCreated()) return false;
        try
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO notifications(title, body, priority, created_at)
                VALUES($title, $body, $priority, $at)
                """;
            cmd.Parameters.AddWithValue("$title", notification.Title);
            cmd.Parameters.AddWithValue("$body", notification.Body);
            cmd.Parameters.AddWithValue("$priority", (int)notification.Priority);
            cmd.Parameters.AddWithValue("$at", notification.Timestamp.ToString("O", CultureInfo.InvariantCulture));
            cmd.ExecuteNonQuery();

            using var trim = connection.CreateCommand();
            trim.CommandText = "DELETE FROM notifications WHERE id NOT IN (SELECT id FROM notifications ORDER BY id DESC LIMIT 200)";
            trim.ExecuteNonQuery();
            return true;
        }
        catch (Exception ex)
        {
            FileLogger.Write($"sqlite notification append failed: {ex.Message}");
            return false;
        }
    }
}
