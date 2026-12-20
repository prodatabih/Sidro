using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sidro.Core;

namespace Sidro.Data;

public static class SidroDatabaseInitializer
{
    public const int CurrentSchemaVersion = 1;

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS schema_migrations (
            version     INTEGER PRIMARY KEY,
            applied_at  TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS statuses (
            id          TEXT PRIMARY KEY,
            name        TEXT NOT NULL,
            color       TEXT NOT NULL DEFAULT '#4A5568',
            is_default  INTEGER NOT NULL DEFAULT 0,
            is_closed   INTEGER NOT NULL DEFAULT 0,
            sort_order  INTEGER NOT NULL DEFAULT 0,
            updated_at  TEXT NOT NULL,
            updated_by  TEXT NOT NULL,
            is_deleted  INTEGER NOT NULL DEFAULT 0,
            server_seq  INTEGER NULL,
            dirty       INTEGER NOT NULL DEFAULT 0
        );

        CREATE TABLE IF NOT EXISTS categories (
            id          TEXT PRIMARY KEY,
            name        TEXT NOT NULL,
            color       TEXT NOT NULL DEFAULT '#0D9488',
            allow_ai    INTEGER NOT NULL DEFAULT 1,
            parent_id   TEXT NULL REFERENCES categories(id),
            sort_order  INTEGER NOT NULL DEFAULT 0,
            updated_at  TEXT NOT NULL,
            updated_by  TEXT NOT NULL,
            is_deleted  INTEGER NOT NULL DEFAULT 0,
            server_seq  INTEGER NULL,
            dirty       INTEGER NOT NULL DEFAULT 0
        );

        CREATE TABLE IF NOT EXISTS items (
            id            TEXT PRIMARY KEY,
            parent_id     TEXT NULL REFERENCES items(id),
            title         TEXT NOT NULL,
            body          TEXT NOT NULL DEFAULT '',
            source_type   TEXT NOT NULL DEFAULT 'manual',
            source_app    TEXT NULL,
            source_ref    TEXT NULL,
            source_url    TEXT NULL,
            sender_name   TEXT NULL,
            sender_email  TEXT NULL,
            received_at   TEXT NULL,
            status_id     TEXT NOT NULL REFERENCES statuses(id),
            priority      INTEGER NOT NULL DEFAULT 2,
            due_on        TEXT NULL,
            due_time      TEXT NULL,
            ai_access     TEXT NOT NULL DEFAULT 'allow',
            ai_access_why TEXT NULL,
            ai_summary    TEXT NULL,
            created_at    TEXT NOT NULL,
            updated_at    TEXT NOT NULL,
            updated_by    TEXT NOT NULL,
            is_deleted    INTEGER NOT NULL DEFAULT 0,
            server_seq    INTEGER NULL,
            dirty         INTEGER NOT NULL DEFAULT 0
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_items_source_ref ON items(source_ref) WHERE source_ref IS NOT NULL;
        CREATE INDEX IF NOT EXISTS ix_items_status_deleted ON items(status_id, is_deleted);
        CREATE INDEX IF NOT EXISTS ix_items_due_on ON items(due_on);
        CREATE INDEX IF NOT EXISTS ix_items_parent_id ON items(parent_id);

        CREATE TABLE IF NOT EXISTS item_categories (
            item_id     TEXT NOT NULL REFERENCES items(id),
            category_id TEXT NOT NULL REFERENCES categories(id),
            updated_at  TEXT NOT NULL,
            updated_by  TEXT NOT NULL,
            is_deleted  INTEGER NOT NULL DEFAULT 0,
            server_seq  INTEGER NULL,
            dirty       INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (item_id, category_id)
        );

        CREATE TABLE IF NOT EXISTS attachments (
            id             TEXT PRIMARY KEY,
            item_id        TEXT NOT NULL REFERENCES items(id),
            file_name      TEXT NOT NULL,
            mime_type      TEXT NOT NULL,
            size_bytes     INTEGER NOT NULL,
            sha256         TEXT NOT NULL,
            text_state     TEXT NOT NULL DEFAULT 'none',
            extracted_text TEXT NOT NULL DEFAULT '',
            created_at     TEXT NOT NULL,
            updated_at     TEXT NOT NULL,
            updated_by     TEXT NOT NULL,
            is_deleted     INTEGER NOT NULL DEFAULT 0,
            server_seq     INTEGER NULL,
            dirty          INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS ix_attachments_item_id ON attachments(item_id);

        CREATE TABLE IF NOT EXISTS ai_proposals (
            id              TEXT PRIMARY KEY,
            item_id         TEXT NOT NULL REFERENCES items(id),
            origin          TEXT NOT NULL,
            summary         TEXT NULL,
            categories_json TEXT NOT NULL DEFAULT '[]',
            priority        INTEGER NULL,
            due_on          TEXT NULL,
            subtasks_json   TEXT NOT NULL DEFAULT '[]',
            state           TEXT NOT NULL DEFAULT 'pending',
            decided_at      TEXT NULL,
            created_at      TEXT NOT NULL,
            updated_at      TEXT NOT NULL,
            updated_by      TEXT NOT NULL,
            is_deleted      INTEGER NOT NULL DEFAULT 0,
            server_seq      INTEGER NULL,
            dirty           INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS ix_ai_proposals_item_state ON ai_proposals(item_id, state);

        CREATE TABLE IF NOT EXISTS privacy_rules (
            id         TEXT PRIMARY KEY,
            match_type TEXT NOT NULL,
            pattern    TEXT NOT NULL,
            ai_access  TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            updated_by TEXT NOT NULL,
            is_deleted INTEGER NOT NULL DEFAULT 0,
            server_seq INTEGER NULL,
            dirty      INTEGER NOT NULL DEFAULT 0
        );

        CREATE TABLE IF NOT EXISTS sync_state (
            id             TEXT PRIMARY KEY,
            device_id      TEXT NOT NULL,
            server_url     TEXT NULL,
            last_pull_seq  INTEGER NOT NULL DEFAULT 0,
            schema_version INTEGER NOT NULL DEFAULT 1
        );

        CREATE TABLE IF NOT EXISTS blob_state (
            sha256     TEXT PRIMARY KEY,
            present    INTEGER NOT NULL DEFAULT 1,
            size_bytes INTEGER NOT NULL DEFAULT 0,
            updated_at TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS ocr_queue (
            attachment_id TEXT PRIMARY KEY,
            item_id       TEXT NOT NULL,
            sha256        TEXT NOT NULL,
            mime_type     TEXT NOT NULL,
            state         TEXT NOT NULL DEFAULT 'pending',
            attempts      INTEGER NOT NULL DEFAULT 0,
            last_error    TEXT NULL,
            enqueued_at   TEXT NOT NULL,
            updated_at    TEXT NULL
        );

        CREATE TABLE IF NOT EXISTS audit_log (
            id         INTEGER PRIMARY KEY AUTOINCREMENT,
            timestamp  TEXT NOT NULL,
            event_type TEXT NOT NULL,
            actor      TEXT NOT NULL,
            target_id  TEXT NULL,
            detail     TEXT NULL
        );

        CREATE TABLE IF NOT EXISTS settings (
            key        TEXT PRIMARY KEY,
            value      TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS failed_ingests (
            id          TEXT PRIMARY KEY,
            file_name   TEXT NOT NULL,
            source_app  TEXT NOT NULL,
            reason      TEXT NOT NULL,
            stored_path TEXT NULL,
            is_private  INTEGER NOT NULL DEFAULT 0,
            created_at  TEXT NOT NULL,
            resolved    INTEGER NOT NULL DEFAULT 0
        );

        CREATE TABLE IF NOT EXISTS ai_connections (
            id           TEXT PRIMARY KEY,
            name         TEXT NOT NULL,
            token_hash   TEXT NOT NULL UNIQUE,
            scopes       TEXT NOT NULL,
            created_at   TEXT NOT NULL,
            expires_at   TEXT NOT NULL,
            last_used_at TEXT NULL,
            revoked_at   TEXT NULL
        );

        CREATE TABLE IF NOT EXISTS devices (
            id            TEXT PRIMARY KEY,
            name          TEXT NOT NULL,
            platform      TEXT NOT NULL DEFAULT 'desktop',
            token_hash    TEXT NOT NULL UNIQUE,
            last_pull_seq INTEGER NOT NULL DEFAULT 0,
            created_at    TEXT NOT NULL,
            last_seen_at  TEXT NULL,
            revoked_at    TEXT NULL
        );

        CREATE TABLE IF NOT EXISTS sync_seq (
            id       INTEGER PRIMARY KEY CHECK (id = 1),
            next_seq INTEGER NOT NULL DEFAULT 1
        );
        INSERT OR IGNORE INTO sync_seq (id, next_seq) VALUES (1, 1);

        CREATE TABLE IF NOT EXISTS conflict_log (
            id            TEXT PRIMARY KEY,
            table_name    TEXT NOT NULL,
            row_id        TEXT NOT NULL,
            winner_json   TEXT NOT NULL,
            loser_json    TEXT NOT NULL,
            winner_device TEXT NOT NULL,
            loser_device  TEXT NOT NULL,
            created_at    TEXT NOT NULL,
            restored_at   TEXT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_conflict_log_created ON conflict_log(created_at DESC);

        CREATE VIRTUAL TABLE IF NOT EXISTS items_fts USING fts5(
            item_id UNINDEXED,
            title,
            sender,
            body,
            attachments_text,
            tokenize = "unicode61 remove_diacritics 2",
            prefix = '2 3 4'
        );

        CREATE VIEW IF NOT EXISTS ai_items AS
        WITH RECURSIVE denied_cats(id) AS (
            SELECT id FROM categories WHERE allow_ai = 0 AND is_deleted = 0
            UNION ALL
            SELECT c.id FROM categories c
            INNER JOIN denied_cats dc ON c.parent_id = dc.id
            WHERE c.is_deleted = 0
        ),
        visible_items AS (
            SELECT i.*
            FROM items i
            WHERE i.is_deleted = 0
              AND i.ai_access = 'allow'
              AND NOT EXISTS (
                  SELECT 1 FROM item_categories ic
                  INNER JOIN denied_cats dc ON ic.category_id = dc.id
                  WHERE ic.item_id = i.id AND ic.is_deleted = 0
              )
        )
        SELECT v.*
        FROM visible_items v
        WHERE v.parent_id IS NULL
           OR EXISTS (SELECT 1 FROM visible_items p WHERE p.id = v.parent_id);

        CREATE VIEW IF NOT EXISTS ai_attachments AS
        SELECT a.*
        FROM attachments a
        INNER JOIN ai_items i ON a.item_id = i.id
        WHERE a.is_deleted = 0;
        """;

    public static async Task InitializeAsync(SidroDbContext db, SidroDataOptions options, CancellationToken ct = default)
    {
        Directory.CreateDirectory(options.DataDirectory);
        Directory.CreateDirectory(options.BlobsDirectory);
        Directory.CreateDirectory(options.FailedDirectory);

        var conn = (SqliteConnection)db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
        {
            await conn.OpenAsync(ct);
        }

        await ExecNonQueryAsync(conn, "PRAGMA journal_mode = WAL;", ct);
        await ExecNonQueryAsync(conn, "PRAGMA foreign_keys = ON;", ct);
        await ExecNonQueryAsync(conn, "PRAGMA busy_timeout = 5000;", ct);
        await ExecNonQueryAsync(conn, SchemaSql, ct);

        var now = SidroTime.UtcNow();
        await ExecNonQueryAsync(conn,
            "INSERT OR IGNORE INTO schema_migrations (version, applied_at) VALUES (@v, @at);",
            ct,
            ("@v", CurrentSchemaVersion),
            ("@at", now));

        // Ensure local sync_state / device_id exists
        var deviceId = await EnsureDeviceIdAsync(conn, ct);

        // Seed default statuses with fixed deterministic UUIDs (no duplicates on sync)
        var statuses = new (string Id, string Name, string Color, int IsDefault, int IsClosed, int Sort)[]
        {
            (SidroIds.StatusInbox, "Inbox", "#3B82F6", 1, 0, 0),
            (SidroIds.StatusInProgress, "U toku", "#F59E0B", 0, 0, 1),
            (SidroIds.StatusWaiting, "Čeka", "#8B5CF6", 0, 0, 2),
            (SidroIds.StatusDone, "Završeno", "#10B981", 0, 1, 3)
        };

        foreach (var s in statuses)
        {
            await ExecNonQueryAsync(conn, """
                INSERT OR IGNORE INTO statuses (id, name, color, is_default, is_closed, sort_order, updated_at, updated_by, is_deleted, server_seq, dirty)
                VALUES (@id, @name, @color, @def, @closed, @sort, @at, @by, 0, NULL, 0);
                """, ct,
                ("@id", s.Id), ("@name", s.Name), ("@color", s.Color),
                ("@def", s.IsDefault), ("@closed", s.IsClosed), ("@sort", s.Sort),
                ("@at", now), ("@by", deviceId));
        }

        // Seed default categories with fixed deterministic UUIDs
        var categories = new (string Id, string Name, string Color, int AllowAi, int Sort)[]
        {
            (SidroIds.CategoryWork, "Posao", "#0D9488", 1, 0),
            (SidroIds.CategoryBills, "Računi", "#EA580C", 1, 1),
            (SidroIds.CategoryPersonal, "Lično", "#6366F1", 0, 2),
            (SidroIds.CategoryFinance, "Finansije", "#DC2626", 0, 3),
            (SidroIds.CategoryProjects, "Projekti", "#0284C7", 1, 4)
        };

        foreach (var c in categories)
        {
            await ExecNonQueryAsync(conn, """
                INSERT OR IGNORE INTO categories (id, name, color, allow_ai, parent_id, sort_order, updated_at, updated_by, is_deleted, server_seq, dirty)
                VALUES (@id, @name, @color, @ai, NULL, @sort, @at, @by, 0, NULL, 0);
                """, ct,
                ("@id", c.Id), ("@name", c.Name), ("@color", c.Color),
                ("@ai", c.AllowAi), ("@sort", c.Sort),
                ("@at", now), ("@by", deviceId));
        }

        // Seed default local settings
        var docsDir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrWhiteSpace(docsDir))
            docsDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var defaultWatchedFolder = Path.Combine(docsDir, "Sidro Inbox");

        var defaultSettings = new (string Key, string Value)[]
        {
            ("hotkey", "Ctrl+Alt+Space"),
            ("watched_folder", defaultWatchedFolder),
            ("watched_folder_enabled", "true"),
            ("ai_default_manual", "allow"),
            ("ai_default_email", "allow"),
            ("ai_default_pdf", "allow"),
            ("ocr_languages", "bos+hrv+srp_latn+eng")
        };

        foreach (var (key, value) in defaultSettings)
        {
            await ExecNonQueryAsync(conn, """
                INSERT OR IGNORE INTO settings (key, value, updated_at)
                VALUES (@k, @v, @at);
                """, ct,
                ("@k", key), ("@v", value), ("@at", now));
        }
    }

    private static async Task<string> EnsureDeviceIdAsync(SqliteConnection conn, CancellationToken ct)
    {
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT device_id FROM sync_state WHERE id = 'local' LIMIT 1;";
            var existing = await cmd.ExecuteScalarAsync(ct) as string;
            if (!string.IsNullOrWhiteSpace(existing))
                return existing;
        }

        var deviceId = SidroIds.NewManualId();
        await ExecNonQueryAsync(conn, """
            INSERT OR IGNORE INTO sync_state (id, device_id, server_url, last_pull_seq, schema_version)
            VALUES ('local', @dev, NULL, 0, @ver);
            """, ct,
            ("@dev", deviceId),
            ("@ver", CurrentSchemaVersion));

        return deviceId;
    }

    private static async Task ExecNonQueryAsync(
        SqliteConnection conn,
        string sql,
        CancellationToken ct,
        params (string Name, object? Value)[] parameters)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
