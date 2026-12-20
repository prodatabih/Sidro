using Microsoft.Data.Sqlite;
using Sidro.Core;

namespace Sidro.Vault;

/// <summary>
/// Manages the dedicated encrypted SQLite file (sidro-vault.db).
/// Stores ONLY ciphertext and KDF metadata — zero plaintext titles, usernames, or secrets.
/// </summary>
public sealed class VaultStore
{
    private readonly string _connectionString;
    private readonly string _dbPath;
    private bool _initialized;
    private readonly SemaphoreSlim _initLock = new(1, 1);

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS vault_meta (
            id                  TEXT PRIMARY KEY CHECK (id = 'vault'),
            kdf                 TEXT NOT NULL,
            kdf_params_json     TEXT NOT NULL,
            salt                TEXT NOT NULL,
            wrapped_vk_password TEXT NOT NULL,
            wrapped_vk_recovery TEXT NOT NULL,
            key_version         INTEGER NOT NULL DEFAULT 1,
            created_at          TEXT NOT NULL,
            updated_at          TEXT NOT NULL,
            updated_by          TEXT NOT NULL,
            is_deleted          INTEGER NOT NULL DEFAULT 0,
            server_seq          INTEGER NULL,
            dirty               INTEGER NOT NULL DEFAULT 0
        );

        CREATE TABLE IF NOT EXISTS vault_items (
            id                TEXT PRIMARY KEY,
            payload_encrypted TEXT NOT NULL,
            nonce             TEXT NOT NULL,
            key_version       INTEGER NOT NULL,
            created_at        TEXT NOT NULL,
            updated_at        TEXT NOT NULL,
            updated_by        TEXT NOT NULL,
            is_deleted        INTEGER NOT NULL DEFAULT 0,
            server_seq        INTEGER NULL,
            dirty             INTEGER NOT NULL DEFAULT 0
        );
        """;

    public VaultStore(VaultOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.VaultDbPath))
            throw new ArgumentException("VaultDbPath je obavezan.", nameof(options));

        _dbPath = options.VaultDbPath;
        var dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        _connectionString = $"Data Source={_dbPath};Cache=Shared;Mode=ReadWriteCreate;";
    }

    public string DbPath => _dbPath;

    public async Task EnsureInitializedAsync(CancellationToken ct = default)
    {
        if (_initialized) return;
        await _initLock.WaitAsync(ct);
        try
        {
            if (_initialized) return;
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct);
            await ExecAsync(conn, "PRAGMA journal_mode = WAL;", ct);
            await ExecAsync(conn, "PRAGMA busy_timeout = 5000;", ct);
            await ExecAsync(conn, SchemaSql, ct);
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task<VaultMetaRecord?> GetMetaAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, kdf, kdf_params_json, salt, wrapped_vk_password, wrapped_vk_recovery,
                   key_version, created_at, updated_at, updated_by, is_deleted, server_seq, dirty
            FROM vault_meta
            WHERE id = 'vault' AND is_deleted = 0
            LIMIT 1;
            """;

        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
            return null;

        return new VaultMetaRecord
        {
            Id = r.GetString(0),
            Kdf = r.GetString(1),
            KdfParamsJson = r.GetString(2),
            Salt = r.GetString(3),
            WrappedVkPassword = r.GetString(4),
            WrappedVkRecovery = r.GetString(5),
            KeyVersion = r.GetInt32(6),
            CreatedAt = r.GetString(7),
            UpdatedAt = r.GetString(8),
            UpdatedBy = r.GetString(9),
            IsDeleted = r.GetInt32(10) != 0,
            ServerSeq = r.IsDBNull(11) ? null : r.GetInt64(11),
            Dirty = r.GetInt32(12) != 0
        };
    }

    /// <summary>
    /// Writes vault_meta. If rejectDifferentExisting is true (REST PUT /api/vault/meta),
    /// rejects conflicting meta from a different vault with false (HTTP 409).
    /// </summary>
    public async Task<bool> SaveMetaAsync(VaultMetaRecord meta, bool rejectDifferentExisting = false, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        if (rejectDifferentExisting)
        {
            var existing = await GetMetaAsync(ct);
            if (existing != null &&
                !string.Equals(existing.CreatedAt, meta.CreatedAt, StringComparison.Ordinal) &&
                !string.Equals(existing.Salt, meta.Salt, StringComparison.Ordinal))
            {
                return false;
            }
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO vault_meta (
                id, kdf, kdf_params_json, salt, wrapped_vk_password, wrapped_vk_recovery,
                key_version, created_at, updated_at, updated_by, is_deleted, server_seq, dirty
            )
            VALUES (
                'vault', @kdf, @kdfParams, @salt, @wPass, @wRec,
                @kv, @created, @updated, @by, @del, @seq, @dirty
            )
            ON CONFLICT(id) DO UPDATE SET
                kdf = excluded.kdf,
                kdf_params_json = excluded.kdf_params_json,
                salt = excluded.salt,
                wrapped_vk_password = excluded.wrapped_vk_password,
                wrapped_vk_recovery = excluded.wrapped_vk_recovery,
                key_version = excluded.key_version,
                updated_at = excluded.updated_at,
                updated_by = excluded.updated_by,
                is_deleted = excluded.is_deleted,
                server_seq = excluded.server_seq,
                dirty = excluded.dirty;
            """;

        cmd.Parameters.AddWithValue("@kdf", meta.Kdf);
        cmd.Parameters.AddWithValue("@kdfParams", meta.KdfParamsJson);
        cmd.Parameters.AddWithValue("@salt", meta.Salt);
        cmd.Parameters.AddWithValue("@wPass", meta.WrappedVkPassword);
        cmd.Parameters.AddWithValue("@wRec", meta.WrappedVkRecovery);
        cmd.Parameters.AddWithValue("@kv", meta.KeyVersion);
        cmd.Parameters.AddWithValue("@created", meta.CreatedAt);
        cmd.Parameters.AddWithValue("@updated", meta.UpdatedAt);
        cmd.Parameters.AddWithValue("@by", meta.UpdatedBy);
        cmd.Parameters.AddWithValue("@del", meta.IsDeleted ? 1 : 0);
        cmd.Parameters.AddWithValue("@seq", (object?)meta.ServerSeq ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@dirty", meta.Dirty ? 1 : 0);
        await cmd.ExecuteNonQueryAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<VaultItemCipherRecord>> GetItemsAsync(bool includeDeleted = false, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = includeDeleted
            ? """
              SELECT id, payload_encrypted, nonce, key_version, created_at, updated_at, updated_by, is_deleted, server_seq, dirty
              FROM vault_items
              ORDER BY created_at ASC;
              """
            : """
              SELECT id, payload_encrypted, nonce, key_version, created_at, updated_at, updated_by, is_deleted, server_seq, dirty
              FROM vault_items
              WHERE is_deleted = 0
              ORDER BY created_at ASC;
              """;

        var list = new List<VaultItemCipherRecord>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new VaultItemCipherRecord
            {
                Id = r.GetString(0),
                PayloadEncrypted = r.GetString(1),
                Nonce = r.GetString(2),
                KeyVersion = r.GetInt32(3),
                CreatedAt = r.GetString(4),
                UpdatedAt = r.GetString(5),
                UpdatedBy = r.GetString(6),
                IsDeleted = r.GetInt32(7) != 0,
                ServerSeq = r.IsDBNull(8) ? null : r.GetInt64(8),
                Dirty = r.GetInt32(9) != 0
            });
        }

        return list;
    }

    public async Task UpsertItemAsync(VaultItemCipherRecord item, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await UpsertItemInternalAsync(conn, null, item, ct);
    }

    public async Task<bool> SoftDeleteItemAsync(string id, string deviceId, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE vault_items
            SET is_deleted = 1, updated_at = @at, updated_by = @by, dirty = 1
            WHERE id = @id AND is_deleted = 0;
            """;
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@at", SidroTime.UtcNow());
        cmd.Parameters.AddWithValue("@by", deviceId);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>
    /// Atomically replaces vault_meta and re-encrypted vault_items in one SQLite transaction (used by key rotation and import).
    /// </summary>
    public async Task ReplaceAllInTransactionAsync(
        VaultMetaRecord meta,
        IReadOnlyList<VaultItemCipherRecord> items,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO vault_meta (
                    id, kdf, kdf_params_json, salt, wrapped_vk_password, wrapped_vk_recovery,
                    key_version, created_at, updated_at, updated_by, is_deleted, server_seq, dirty
                )
                VALUES (
                    'vault', @kdf, @kdfParams, @salt, @wPass, @wRec,
                    @kv, @created, @updated, @by, @del, @seq, @dirty
                )
                ON CONFLICT(id) DO UPDATE SET
                    kdf = excluded.kdf,
                    kdf_params_json = excluded.kdf_params_json,
                    salt = excluded.salt,
                    wrapped_vk_password = excluded.wrapped_vk_password,
                    wrapped_vk_recovery = excluded.wrapped_vk_recovery,
                    key_version = excluded.key_version,
                    updated_at = excluded.updated_at,
                    updated_by = excluded.updated_by,
                    is_deleted = excluded.is_deleted,
                    server_seq = excluded.server_seq,
                    dirty = excluded.dirty;
                """;
            cmd.Parameters.AddWithValue("@kdf", meta.Kdf);
            cmd.Parameters.AddWithValue("@kdfParams", meta.KdfParamsJson);
            cmd.Parameters.AddWithValue("@salt", meta.Salt);
            cmd.Parameters.AddWithValue("@wPass", meta.WrappedVkPassword);
            cmd.Parameters.AddWithValue("@wRec", meta.WrappedVkRecovery);
            cmd.Parameters.AddWithValue("@kv", meta.KeyVersion);
            cmd.Parameters.AddWithValue("@created", meta.CreatedAt);
            cmd.Parameters.AddWithValue("@updated", meta.UpdatedAt);
            cmd.Parameters.AddWithValue("@by", meta.UpdatedBy);
            cmd.Parameters.AddWithValue("@del", meta.IsDeleted ? 1 : 0);
            cmd.Parameters.AddWithValue("@seq", (object?)meta.ServerSeq ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@dirty", meta.Dirty ? 1 : 0);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        foreach (var item in items)
        {
            await UpsertItemInternalAsync(conn, tx, item, ct);
        }

        await tx.CommitAsync(ct);
    }

    private static async Task UpsertItemInternalAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        VaultItemCipherRecord item,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO vault_items (
                id, payload_encrypted, nonce, key_version, created_at, updated_at, updated_by, is_deleted, server_seq, dirty
            )
            VALUES (
                @id, @payload, @nonce, @kv, @created, @updated, @by, @del, @seq, @dirty
            )
            ON CONFLICT(id) DO UPDATE SET
                payload_encrypted = excluded.payload_encrypted,
                nonce = excluded.nonce,
                key_version = excluded.key_version,
                updated_at = excluded.updated_at,
                updated_by = excluded.updated_by,
                is_deleted = excluded.is_deleted,
                server_seq = excluded.server_seq,
                dirty = excluded.dirty;
            """;
        cmd.Parameters.AddWithValue("@id", item.Id);
        cmd.Parameters.AddWithValue("@payload", item.PayloadEncrypted);
        cmd.Parameters.AddWithValue("@nonce", item.Nonce);
        cmd.Parameters.AddWithValue("@kv", item.KeyVersion);
        cmd.Parameters.AddWithValue("@created", item.CreatedAt);
        cmd.Parameters.AddWithValue("@updated", item.UpdatedAt);
        cmd.Parameters.AddWithValue("@by", item.UpdatedBy);
        cmd.Parameters.AddWithValue("@del", item.IsDeleted ? 1 : 0);
        cmd.Parameters.AddWithValue("@seq", (object?)item.ServerSeq ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@dirty", item.Dirty ? 1 : 0);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task ExecAsync(SqliteConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
