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
                is_pinned INTEGER NOT NULL DEFAULT 0,
                kind TEXT NOT NULL DEFAULT 'text',
                image_png BLOB,
                content_hash TEXT
            );
            CREATE TABLE IF NOT EXISTS notifications (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                title TEXT NOT NULL,
                body TEXT NOT NULL,
                priority INTEGER NOT NULL DEFAULT 1,
                created_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS ai_messages (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                role TEXT NOT NULL,
                content TEXT NOT NULL,
                created_at TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
        EnsureClipboardColumns(connection); // migrate pre-CLIP-2 databases
        return true;
    }

    /// <summary>Adds CLIP-2 columns to databases created before image support.</summary>
    private static void EnsureClipboardColumns(SqliteConnection connection)
    {
        foreach (var (name, ddl) in new[]
        {
            ("kind", "ALTER TABLE clipboard_items ADD COLUMN kind TEXT NOT NULL DEFAULT 'text'"),
            ("image_png", "ALTER TABLE clipboard_items ADD COLUMN image_png BLOB"),
            ("content_hash", "ALTER TABLE clipboard_items ADD COLUMN content_hash TEXT"),
        })
        {
            using var check = connection.CreateCommand();
            check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('clipboard_items') WHERE name = $name";
            check.Parameters.AddWithValue("$name", name);
            long exists = Convert.ToInt64(check.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
            if (exists == 0)
            {
                using var alter = connection.CreateCommand();
                alter.CommandText = ddl;
                alter.ExecuteNonQuery();
            }
        }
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
            cmd.CommandText = "SELECT id, text, captured_at, is_pinned, kind, image_png, content_hash FROM clipboard_items ORDER BY captured_at DESC";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (Guid.TryParse(reader.GetString(0), out var id)
                    && DateTimeOffset.TryParse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at))
                {
                    bool isImage = string.Equals(reader.GetString(4), "image", StringComparison.OrdinalIgnoreCase);
                    result.Add(new ClipboardEntry
                    {
                        Id = id,
                        Kind = isImage ? ClipboardEntryKind.Image : ClipboardEntryKind.Text,
                        Text = reader.GetString(1),
                        CapturedAt = at,
                        IsPinned = reader.GetInt32(3) != 0,
                        ImagePng = reader.IsDBNull(5) ? null : (byte[])reader.GetValue(5),
                        ContentHash = reader.IsDBNull(6) ? null : reader.GetString(6),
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

    /// <summary>
    /// CLIP-10: total stored bytes (UTF-8 text bytes + PNG blob bytes) and
    /// row count, read in one aggregate query — image bytes never leave the
    /// DB. CAST(text AS BLOB) is load-bearing: plain LENGTH(text) counts
    /// CHARACTERS in SQLite, which would under-report Cyrillic text by 2×.
    /// (0, 0) on any failure; the UI line simply hides.
    /// </summary>
    public (ulong TotalBytes, int EntryCount) GetClipboardStorage()
    {
        if (!EnsureCreated())
        {
            return (0, 0);
        }

        try
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT COUNT(*),
                       COALESCE(SUM(LENGTH(CAST(text AS BLOB))), 0) + COALESCE(SUM(LENGTH(image_png)), 0)
                FROM clipboard_items;
                """;
            using var reader = cmd.ExecuteReader();
            if (reader.Read() && !reader.IsDBNull(0) && !reader.IsDBNull(1))
            {
                return ((ulong)reader.GetInt64(1), (int)Math.Min(reader.GetInt64(0), int.MaxValue));
            }
        }
        catch (Exception ex)
        {
            FileLogger.Write($"sqlite clipboard storage size failed: {ex.Message}");
        }

        return (0, 0);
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
                INSERT INTO clipboard_items(id, text, captured_at, is_pinned, kind, image_png, content_hash)
                VALUES($id, $text, $at, $pinned, $kind, $png, $hash)
                """;
            insert.Parameters.AddWithValue("$id", string.Empty);
            insert.Parameters.AddWithValue("$text", string.Empty);
            insert.Parameters.AddWithValue("$at", string.Empty);
            insert.Parameters.AddWithValue("$pinned", 0);
            insert.Parameters.AddWithValue("$kind", "text");
            insert.Parameters.AddWithValue("$png", DBNull.Value);
            insert.Parameters.AddWithValue("$hash", DBNull.Value);
            foreach (var entry in snapshot)
            {
                bool isImage = entry.Kind == ClipboardEntryKind.Image;
                insert.Parameters["$id"].Value = entry.Id.ToString("D");
                insert.Parameters["$text"].Value = isImage ? string.Empty : entry.Text;
                insert.Parameters["$at"].Value = entry.CapturedAt.ToString("O", CultureInfo.InvariantCulture);
                insert.Parameters["$pinned"].Value = entry.IsPinned ? 1 : 0;
                insert.Parameters["$kind"].Value = isImage ? "image" : "text";
                insert.Parameters["$png"].Value = isImage && entry.ImagePng is not null
                    ? entry.ImagePng
                    : DBNull.Value;
                insert.Parameters["$hash"].Value = (object?)entry.ContentHash ?? DBNull.Value;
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
    /// Incremental persist (CLIP-2 review #4): upsert current rows by Id and
    /// delete rows no longer present — a pin toggle no longer rewrites every
    /// image BLOB. Full-rewrite <see cref="SaveClipboard"/> remains for migration/tests.
    /// </summary>
    public bool UpsertClipboard(IEnumerable<ClipboardEntry> entries)
    {
        if (!EnsureCreated()) return false;
        try
        {
            var snapshot = entries.ToList();
            using var connection = Open();
            using var transaction = connection.BeginTransaction();

            using var upsert = connection.CreateCommand();
            upsert.Transaction = transaction;
            upsert.CommandText = """
                INSERT INTO clipboard_items(id, text, captured_at, is_pinned, kind, image_png, content_hash)
                VALUES($id, $text, $at, $pinned, $kind, $png, $hash)
                ON CONFLICT(id) DO UPDATE SET
                    text=excluded.text, captured_at=excluded.captured_at,
                    is_pinned=excluded.is_pinned, kind=excluded.kind,
                    image_png=excluded.image_png, content_hash=excluded.content_hash
                """;
            upsert.Parameters.AddWithValue("$id", string.Empty);
            upsert.Parameters.AddWithValue("$text", string.Empty);
            upsert.Parameters.AddWithValue("$at", string.Empty);
            upsert.Parameters.AddWithValue("$pinned", 0);
            upsert.Parameters.AddWithValue("$kind", "text");
            upsert.Parameters.AddWithValue("$png", DBNull.Value);
            upsert.Parameters.AddWithValue("$hash", DBNull.Value);
            foreach (var entry in snapshot)
            {
                bool isImage = entry.Kind == ClipboardEntryKind.Image;
                upsert.Parameters["$id"].Value = entry.Id.ToString("D");
                upsert.Parameters["$text"].Value = isImage ? string.Empty : entry.Text;
                upsert.Parameters["$at"].Value = entry.CapturedAt.ToString("O", CultureInfo.InvariantCulture);
                upsert.Parameters["$pinned"].Value = entry.IsPinned ? 1 : 0;
                upsert.Parameters["$kind"].Value = isImage ? "image" : "text";
                upsert.Parameters["$png"].Value = isImage && entry.ImagePng is not null ? entry.ImagePng : DBNull.Value;
                upsert.Parameters["$hash"].Value = (object?)entry.ContentHash ?? DBNull.Value;
                upsert.ExecuteNonQuery();
            }

            using var prune = connection.CreateCommand();
            prune.Transaction = transaction;
            if (snapshot.Count == 0)
            {
                prune.CommandText = "DELETE FROM clipboard_items";
            }
            else
            {
                var names = new List<string>(snapshot.Count);
                for (int i = 0; i < snapshot.Count; i++)
                {
                    string name = "$keep" + i;
                    names.Add(name);
                    prune.Parameters.AddWithValue(name, snapshot[i].Id.ToString("D"));
                }

                prune.CommandText = $"DELETE FROM clipboard_items WHERE id NOT IN ({string.Join(", ", names)})";
            }

            prune.ExecuteNonQuery();
            transaction.Commit();
            return true;
        }
        catch (Exception ex)
        {
            FileLogger.Write($"sqlite clipboard upsert failed: {ex.Message}");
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

    /// <summary>
    /// NOTIF-7: deletes ONE persisted notification. Rows carry no stable id
    /// in the model, so identity is the stored triple (created_at, title,
    /// body) — exactly what AppendNotification wrote — limited to a single
    /// row so exact duplicates lose only one copy. Zero matched rows (a
    /// transient, never-persisted item) still counts as committed: the
    /// desired end state — "this notification is not in the DB" — holds.
    /// </summary>
    public bool DeleteNotification(IslandNotification notification)
    {
        if (!EnsureCreated()) return false;
        try
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                DELETE FROM notifications
                WHERE id IN (SELECT id FROM notifications
                             WHERE created_at = $at AND title = $title AND body = $body
                             ORDER BY id DESC LIMIT 1);
                """;
            cmd.Parameters.AddWithValue("$title", notification.Title);
            cmd.Parameters.AddWithValue("$body", notification.Body);
            cmd.Parameters.AddWithValue("$at", notification.Timestamp.ToString("O", CultureInfo.InvariantCulture));
            int deleted = cmd.ExecuteNonQuery();
            if (deleted == 0)
            {
                // Zero rows: either a transient item (legitimate — nothing was
                // persisted) or a triple mismatch (corrupt created_at that
                // LoadNotifications replaced with Now, or a future write-format
                // change). Log it: the row would silently resurrect on restart.
                FileLogger.Write(
                    $"sqlite notification delete matched 0 rows (title='{notification.Title}'); " +
                    "transient item or triple mismatch — row may reappear after restart");
            }

            return true;
        }
        catch (Exception ex)
        {
            FileLogger.Write($"sqlite notification delete failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Deletes every persisted notification (NOTIF-2). Returns true only when committed.</summary>
    public bool ClearNotifications()
    {
        if (!EnsureCreated()) return false;
        try
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM notifications";
            cmd.ExecuteNonQuery();
            return true;
        }
        catch (Exception ex)
        {
            FileLogger.Write($"sqlite notifications clear failed: {ex.Message}");
            return false;
        }
    }

    // ---------------------------------------------------------------- AI dialog (AI-3)

    /// <summary>Loads the most recent dialog rows in chronological order (oldest first).</summary>
    public List<(string Role, string Content)> LoadAiConversation(int limit = 40)
    {
        if (!EnsureCreated()) return new List<(string, string)>();
        var result = new List<(string, string)>();
        try
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT role, content FROM ai_messages
                WHERE id IN (SELECT id FROM ai_messages ORDER BY id DESC LIMIT $limit)
                ORDER BY id ASC
                """;
            cmd.Parameters.AddWithValue("$limit", Math.Max(0, limit));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add((reader.GetString(0), reader.GetString(1)));
            }
        }
        catch (Exception ex)
        {
            FileLogger.Write($"sqlite ai conversation load failed: {ex.Message}");
        }

        return result;
    }

    /// <summary>Persists one dialog turn. Only user/assistant rows are ever stored (never the system prompt).</summary>
    public bool AppendAiMessage(string role, string content)
    {
        if (!EnsureCreated()) return false;
        if (!string.Equals(role, "user", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        try
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO ai_messages(role, content, created_at)
                VALUES($role, $content, $at)
                """;
            cmd.Parameters.AddWithValue("$role", role.ToLowerInvariant());
            cmd.Parameters.AddWithValue("$content", content);
            cmd.Parameters.AddWithValue("$at", DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
            cmd.ExecuteNonQuery();

            using var trim = connection.CreateCommand();
            trim.CommandText = "DELETE FROM ai_messages WHERE id NOT IN (SELECT id FROM ai_messages ORDER BY id DESC LIMIT 200)";
            trim.ExecuteNonQuery();
            return true;
        }
        catch (Exception ex)
        {
            FileLogger.Write($"sqlite ai message append failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Persists one completed user+assistant exchange atomically: both rows and
    /// the 200-row trim run in a single transaction, so a failure cannot leave
    /// an orphan turn that resurrects misaligned on the next load (AI-3 review).
    /// A blank side writes nothing at all.
    /// </summary>
    public bool AppendAiTurn(string userContent, string assistantContent)
    {
        if (!EnsureCreated()) return false;
        if (string.IsNullOrWhiteSpace(userContent) || string.IsNullOrWhiteSpace(assistantContent))
        {
            return false;
        }

        try
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO ai_messages(role, content, created_at)
                VALUES($role, $content, $at)
                """;
            insert.Parameters.AddWithValue("$role", "user");
            insert.Parameters.AddWithValue("$content", string.Empty);
            insert.Parameters.AddWithValue("$at", string.Empty);
            foreach (var (role, content) in new[] { ("user", userContent), ("assistant", assistantContent) })
            {
                insert.Parameters["$role"].Value = role;
                insert.Parameters["$content"].Value = content;
                insert.Parameters["$at"].Value = DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture);
                insert.ExecuteNonQuery();
            }

            using var trim = connection.CreateCommand();
            trim.Transaction = transaction;
            trim.CommandText = "DELETE FROM ai_messages WHERE id NOT IN (SELECT id FROM ai_messages ORDER BY id DESC LIMIT 200)";
            trim.ExecuteNonQuery();
            transaction.Commit();
            return true;
        }
        catch (Exception ex)
        {
            FileLogger.Write($"sqlite ai turn append failed: {ex.Message}");
            return false;
        }
    }

    public bool ClearAiConversation()
    {
        if (!EnsureCreated()) return false;
        try
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM ai_messages";
            cmd.ExecuteNonQuery();
            return true;
        }
        catch (Exception ex)
        {
            FileLogger.Write($"sqlite ai conversation clear failed: {ex.Message}");
            return false;
        }
    }
}
