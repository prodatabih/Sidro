using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sidro.Core;
using Sidro.Core.Entities;
using Sidro.Data;
using Sidro.Vault;

namespace Sidro.Api.Services;

/// <summary>
/// Server-side synchronization engine (Phase 7):
/// - Assigns monotonic server_seq on every accepted mutation
/// - Clamps future client timestamps to server UTC now
/// - Resolves conflicts deterministically (updated_at, tie-breaker device_id) and records losers in conflict_log (AC-07)
/// - Syncs all 7 main tables + encrypted vault_meta & vault_items
/// - Rebuilds FTS5 in the same transaction
/// </summary>
public sealed class SyncServerService
{
    public const int MaxBatchSize = 500;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static readonly SemaphoreSlim ServerSyncGate = new(1, 1);

    private readonly SidroDbContext _db;
    private readonly ItemRepository _items;
    private readonly VaultStore _vault;

    public SyncServerService(SidroDbContext db, ItemRepository items, VaultStore vault)
    {
        _db = db;
        _items = items;
        _vault = vault;
    }

    public async Task<SyncPushResponse> PushAsync(SyncPushRequest request, string? authenticatedDeviceId, CancellationToken ct = default)
    {
        if (request.SchemaVersion != SidroDatabaseInitializer.CurrentSchemaVersion)
            throw new SchemaMismatchException(request.SchemaVersion, SidroDatabaseInitializer.CurrentSchemaVersion);

        await ServerSyncGate.WaitAsync(ct);
        try
        {
            // Promote any direct server-side REST/Web/OCR/Vault mutations to monotonic server_seq first
            // so conflict detection (existing.ServerSeq == env.BaseSeq) and pull ordering are exact.
            await PromoteDirtyRowsIfNeededAsync(ct);

            var rows = request.Rows.Take(MaxBatchSize).ToList();
            var serverNow = DateTimeOffset.UtcNow;
            var serverNowIso = serverNow.ToString("O");
            var results = new List<SyncPushAck>(rows.Count);
            var ftsItemsToUpdate = new HashSet<string>(StringComparer.Ordinal);

            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            await _db.Database.ExecuteSqlRawAsync("PRAGMA defer_foreign_keys = ON;", ct);

            foreach (var env in rows)
            {
                var clampedUpdatedAt = ClampTimestampToServerNow(env.UpdatedAt, serverNow);
                var effectiveDevice = string.IsNullOrWhiteSpace(env.UpdatedBy)
                    ? (authenticatedDeviceId ?? request.DeviceId)
                    : env.UpdatedBy;

                if (env.Table is SyncTables.VaultMeta or SyncTables.VaultItems)
                {
                    var vaultAck = await ProcessVaultPushRowAsync(env, clampedUpdatedAt, effectiveDevice, serverNowIso, ct);
                    results.Add(vaultAck);
                    continue;
                }

                var ack = env.Table switch
                {
                    SyncTables.Statuses => await MergeEntityAsync(
                        env, clampedUpdatedAt, effectiveDevice, serverNowIso,
                        () => _db.Statuses.FirstOrDefaultAsync(x => x.Id == env.RowId, ct),
                        e => _db.Statuses.Add(e),
                        ct),
                    SyncTables.Categories => await MergeEntityAsync(
                        env, clampedUpdatedAt, effectiveDevice, serverNowIso,
                        () => _db.Categories.FirstOrDefaultAsync(x => x.Id == env.RowId, ct),
                        e => _db.Categories.Add(e),
                        ct),
                    SyncTables.Items => await MergeEntityAsync(
                        env, clampedUpdatedAt, effectiveDevice, serverNowIso,
                        () => _db.Items.FirstOrDefaultAsync(x => x.Id == env.RowId, ct),
                        e => _db.Items.Add(e),
                        ct,
                        onApplied: e => ftsItemsToUpdate.Add(e.Id)),
                    SyncTables.ItemCategories => await MergeItemCategoryAsync(env, clampedUpdatedAt, effectiveDevice, serverNowIso, ct),
                    SyncTables.Attachments => await MergeEntityAsync(
                        env, clampedUpdatedAt, effectiveDevice, serverNowIso,
                        () => _db.Attachments.FirstOrDefaultAsync(x => x.Id == env.RowId, ct),
                        e => _db.Attachments.Add(e),
                        ct,
                        onApplied: e => ftsItemsToUpdate.Add(e.ItemId)),
                    SyncTables.AiProposals => await MergeEntityAsync(
                        env, clampedUpdatedAt, effectiveDevice, serverNowIso,
                        () => _db.AiProposals.FirstOrDefaultAsync(x => x.Id == env.RowId, ct),
                        e => _db.AiProposals.Add(e),
                        ct),
                    SyncTables.PrivacyRules => await MergeEntityAsync(
                        env, clampedUpdatedAt, effectiveDevice, serverNowIso,
                        () => _db.PrivacyRules.FirstOrDefaultAsync(x => x.Id == env.RowId, ct),
                        e => _db.PrivacyRules.Add(e),
                        ct),
                    _ => throw new ArgumentException($"Nepoznata sync tabela: {env.Table}")
                };

                results.Add(ack);
            }

            await _db.SaveChangesAsync(ct);

            foreach (var itemId in ftsItemsToUpdate)
            {
                await _items.UpsertFtsRowAsync(itemId, ct);
            }

            var currentSeq = await GetCurrentSeqAsync(ct);
            await tx.CommitAsync(ct);

            return new SyncPushResponse(SidroDatabaseInitializer.CurrentSchemaVersion, currentSeq, results);
        }
        finally
        {
            ServerSyncGate.Release();
        }
    }

    public async Task<SyncPullResponse> PullAsync(
        long since,
        int limit,
        int schemaVersion,
        string? authenticatedDeviceId,
        CancellationToken ct = default)
    {
        if (schemaVersion != SidroDatabaseInitializer.CurrentSchemaVersion)
            throw new SchemaMismatchException(schemaVersion, SidroDatabaseInitializer.CurrentSchemaVersion);

        await ServerSyncGate.WaitAsync(ct);
        try
        {
            // Ensure mutations made directly on the server (Web UI, Android Share Target, OCR, Web Sef)
            // receive monotonic server_seq values so syncing devices pull them reliably.
            await PromoteDirtyRowsIfNeededAsync(ct);

            limit = Math.Clamp(limit, 1, MaxBatchSize);
            var collected = new List<SyncRowEnvelope>();

            // 1. Collect from all 7 main tables
            foreach (var s in await _db.Statuses.AsNoTracking().Where(x => x.ServerSeq != null && x.ServerSeq > since).ToListAsync(ct))
                collected.Add(Wrap(SyncTables.Statuses, s.Id, s));

            foreach (var c in await _db.Categories.AsNoTracking().Where(x => x.ServerSeq != null && x.ServerSeq > since).ToListAsync(ct))
                collected.Add(Wrap(SyncTables.Categories, c.Id, c));

            foreach (var i in await _db.Items.AsNoTracking().Where(x => x.ServerSeq != null && x.ServerSeq > since).ToListAsync(ct))
                collected.Add(Wrap(SyncTables.Items, i.Id, i));

            foreach (var ic in await _db.ItemCategories.AsNoTracking().Where(x => x.ServerSeq != null && x.ServerSeq > since).ToListAsync(ct))
                collected.Add(Wrap(SyncTables.ItemCategories, $"{ic.ItemId}|{ic.CategoryId}", ic));

            foreach (var a in await _db.Attachments.AsNoTracking().Where(x => x.ServerSeq != null && x.ServerSeq > since).ToListAsync(ct))
                collected.Add(Wrap(SyncTables.Attachments, a.Id, a));

            foreach (var p in await _db.AiProposals.AsNoTracking().Where(x => x.ServerSeq != null && x.ServerSeq > since).ToListAsync(ct))
                collected.Add(Wrap(SyncTables.AiProposals, p.Id, p));

            foreach (var r in await _db.PrivacyRules.AsNoTracking().Where(x => x.ServerSeq != null && x.ServerSeq > since).ToListAsync(ct))
                collected.Add(Wrap(SyncTables.PrivacyRules, r.Id, r));

            // 2. Collect encrypted vault rows from sidro-vault.db (ciphertext only!)
            var vMeta = await _vault.GetMetaAsync(ct);
            if (vMeta?.ServerSeq != null && vMeta.ServerSeq > since)
            {
                collected.Add(new SyncRowEnvelope(
                    SyncTables.VaultMeta, "vault", vMeta.ServerSeq, vMeta.ServerSeq,
                    vMeta.UpdatedAt, vMeta.UpdatedBy, vMeta.IsDeleted,
                    JsonSerializer.SerializeToElement(vMeta, JsonOpts)));
            }

            var vItems = await _vault.GetItemsAsync(includeDeleted: true, ct);
            foreach (var vi in vItems.Where(x => x.ServerSeq != null && x.ServerSeq > since))
            {
                collected.Add(new SyncRowEnvelope(
                    SyncTables.VaultItems, vi.Id, vi.ServerSeq, vi.ServerSeq,
                    vi.UpdatedAt, vi.UpdatedBy, vi.IsDeleted,
                    JsonSerializer.SerializeToElement(vi, JsonOpts)));
            }

            collected.Sort((a, b) => (a.ServerSeq ?? 0).CompareTo(b.ServerSeq ?? 0));

            var hasMore = collected.Count > limit;
            var page = hasMore ? collected.Take(limit).ToList() : collected;
            var nextSince = page.Count > 0 ? page[^1].ServerSeq ?? since : since;

            if (!string.IsNullOrWhiteSpace(authenticatedDeviceId))
            {
                var dev = await _db.Devices.FirstOrDefaultAsync(d => d.Id == authenticatedDeviceId, ct);
                if (dev != null && nextSince > dev.LastPullSeq)
                {
                    dev.LastPullSeq = nextSince;
                    dev.LastSeenAt = SidroTime.UtcNow();
                    await _db.SaveChangesAsync(ct);
                }
            }

            return new SyncPullResponse(SidroDatabaseInitializer.CurrentSchemaVersion, nextSince, hasMore, page);
        }
        finally
        {
            ServerSyncGate.Release();
        }
    }

    /// <summary>
    /// Assigns fresh monotonic server_seq numbers to rows written directly on the server
    /// (via Web UI REST endpoints, Share Target, OCR, AI proposals, or Web Sef) and clears their dirty flag.
    /// Must be called while holding <see cref="ServerSyncGate"/>.
    /// </summary>
    private async Task PromoteDirtyRowsIfNeededAsync(CancellationToken ct)
    {
        var hasMainDirty =
            await _db.Statuses.AsNoTracking().AnyAsync(x => x.Dirty, ct) ||
            await _db.Categories.AsNoTracking().AnyAsync(x => x.Dirty, ct) ||
            await _db.Items.AsNoTracking().AnyAsync(x => x.Dirty, ct) ||
            await _db.ItemCategories.AsNoTracking().AnyAsync(x => x.Dirty, ct) ||
            await _db.Attachments.AsNoTracking().AnyAsync(x => x.Dirty, ct) ||
            await _db.AiProposals.AsNoTracking().AnyAsync(x => x.Dirty, ct) ||
            await _db.PrivacyRules.AsNoTracking().AnyAsync(x => x.Dirty, ct);

        var vaultMeta = await _vault.GetMetaAsync(ct);
        var dirtyVaultMeta = vaultMeta?.Dirty == true ? vaultMeta : null;
        var vaultItems = await _vault.GetItemsAsync(includeDeleted: true, ct);
        var dirtyVaultItems = vaultItems
            .Where(x => x.Dirty)
            .OrderBy(x => x.UpdatedAt, StringComparer.Ordinal)
            .ToList();

        if (!hasMainDirty && dirtyVaultMeta == null && dirtyVaultItems.Count == 0)
            return;

        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        if (hasMainDirty)
        {
            foreach (var row in await _db.Statuses.Where(x => x.Dirty).OrderBy(x => x.UpdatedAt).ToListAsync(ct))
            {
                row.ServerSeq = await AllocateNextSeqAsync(ct);
                row.Dirty = false;
            }

            foreach (var row in await _db.Categories.Where(x => x.Dirty)
                .OrderBy(x => x.ParentId == null ? 0 : 1)
                .ThenBy(x => x.UpdatedAt)
                .ToListAsync(ct))
            {
                row.ServerSeq = await AllocateNextSeqAsync(ct);
                row.Dirty = false;
            }

            foreach (var row in await _db.Items.Where(x => x.Dirty)
                .OrderBy(x => x.ParentId == null ? 0 : 1)
                .ThenBy(x => x.UpdatedAt)
                .ToListAsync(ct))
            {
                row.ServerSeq = await AllocateNextSeqAsync(ct);
                row.Dirty = false;
            }

            foreach (var row in await _db.ItemCategories.Where(x => x.Dirty).OrderBy(x => x.UpdatedAt).ToListAsync(ct))
            {
                row.ServerSeq = await AllocateNextSeqAsync(ct);
                row.Dirty = false;
            }

            foreach (var row in await _db.Attachments.Where(x => x.Dirty).OrderBy(x => x.UpdatedAt).ToListAsync(ct))
            {
                row.ServerSeq = await AllocateNextSeqAsync(ct);
                row.Dirty = false;
            }

            foreach (var row in await _db.AiProposals.Where(x => x.Dirty).OrderBy(x => x.UpdatedAt).ToListAsync(ct))
            {
                row.ServerSeq = await AllocateNextSeqAsync(ct);
                row.Dirty = false;
            }

            foreach (var row in await _db.PrivacyRules.Where(x => x.Dirty).OrderBy(x => x.UpdatedAt).ToListAsync(ct))
            {
                row.ServerSeq = await AllocateNextSeqAsync(ct);
                row.Dirty = false;
            }
        }

        if (dirtyVaultMeta != null)
        {
            dirtyVaultMeta.ServerSeq = await AllocateNextSeqAsync(ct);
            dirtyVaultMeta.Dirty = false;
            await _vault.SaveMetaAsync(dirtyVaultMeta, rejectDifferentExisting: false, ct);
        }

        foreach (var vi in dirtyVaultItems)
        {
            vi.ServerSeq = await AllocateNextSeqAsync(ct);
            vi.Dirty = false;
            await _vault.UpsertItemAsync(vi, ct);
        }

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<ConflictDto>> ListConflictsAsync(CancellationToken ct = default)
    {
        var rows = await _db.ConflictLogs.AsNoTracking()
            .OrderByDescending(c => c.CreatedAt)
            .Take(100)
            .ToListAsync(ct);

        return rows.Select(c => new ConflictDto(
            c.Id, c.TableName, c.RowId, c.WinnerDevice, c.LoserDevice,
            c.WinnerJson, c.LoserJson, c.CreatedAt, c.RestoredAt)).ToList();
    }

    /// <summary>
    /// Restores the losing version from conflict_log as a brand-new server_seq mutation (AC-07).
    /// </summary>
    public async Task<ConflictDto?> RestoreConflictAsync(string conflictId, CancellationToken ct = default)
    {
        await ServerSyncGate.WaitAsync(ct);
        try
        {
            var conflict = await _db.ConflictLogs.FirstOrDefaultAsync(c => c.Id == conflictId, ct);
            if (conflict == null) return null;

            var now = SidroTime.UtcNow();
            var loserEl = JsonSerializer.Deserialize<JsonElement>(conflict.LoserJson);

            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            await _db.Database.ExecuteSqlRawAsync("PRAGMA defer_foreign_keys = ON;", ct);

            var seq = await AllocateNextSeqAsync(ct);
            string? ftsItemId = null;

        switch (conflict.TableName)
        {
            case SyncTables.Items:
            {
                var restored = JsonSerializer.Deserialize<ItemEntity>(loserEl.GetRawText(), JsonOpts)!;
                var existing = await _db.Items.FirstOrDefaultAsync(x => x.Id == conflict.RowId, ct);
                if (existing == null)
                {
                    restored.UpdatedAt = now;
                    restored.UpdatedBy = "conflict_restore";
                    restored.ServerSeq = seq;
                    restored.Dirty = false;
                    _db.Items.Add(restored);
                }
                else
                {
                    CopyItemFields(restored, existing, now, "conflict_restore", seq);
                }
                ftsItemId = conflict.RowId;
                break;
            }
            case SyncTables.Categories:
            {
                var restored = JsonSerializer.Deserialize<CategoryEntity>(loserEl.GetRawText(), JsonOpts)!;
                var existing = await _db.Categories.FirstOrDefaultAsync(x => x.Id == conflict.RowId, ct);
                if (existing != null)
                {
                    existing.Name = restored.Name;
                    existing.Color = restored.Color;
                    existing.AllowAi = restored.AllowAi;
                    existing.ParentId = restored.ParentId;
                    existing.SortOrder = restored.SortOrder;
                    existing.IsDeleted = restored.IsDeleted;
                    existing.UpdatedAt = now;
                    existing.UpdatedBy = "conflict_restore";
                    existing.ServerSeq = seq;
                    existing.Dirty = false;
                }
                break;
            }
            case SyncTables.Statuses:
            {
                var restored = JsonSerializer.Deserialize<StatusEntity>(loserEl.GetRawText(), JsonOpts)!;
                var existing = await _db.Statuses.FirstOrDefaultAsync(x => x.Id == conflict.RowId, ct);
                if (existing != null)
                {
                    existing.Name = restored.Name;
                    existing.Color = restored.Color;
                    existing.IsDefault = restored.IsDefault;
                    existing.IsClosed = restored.IsClosed;
                    existing.SortOrder = restored.SortOrder;
                    existing.IsDeleted = restored.IsDeleted;
                    existing.UpdatedAt = now;
                    existing.UpdatedBy = "conflict_restore";
                    existing.ServerSeq = seq;
                    existing.Dirty = false;
                }
                break;
            }
            case SyncTables.VaultItems:
            {
                var restored = JsonSerializer.Deserialize<VaultItemCipherRecord>(loserEl.GetRawText(), JsonOpts)!;
                restored.UpdatedAt = now;
                restored.UpdatedBy = "conflict_restore";
                restored.ServerSeq = seq;
                restored.Dirty = false;
                await _vault.UpsertItemAsync(restored, ct);
                break;
            }
            default:
                throw new NotSupportedException($"Vraćanje konflikta za tabelu '{conflict.TableName}' nije podržano.");
        }

            conflict.RestoredAt = now;
            await _db.SaveChangesAsync(ct);

            if (ftsItemId != null)
            {
                await _items.UpsertFtsRowAsync(ftsItemId, ct);
            }

            await tx.CommitAsync(ct);

            return new ConflictDto(
                conflict.Id, conflict.TableName, conflict.RowId, conflict.WinnerDevice, conflict.LoserDevice,
                conflict.WinnerJson, conflict.LoserJson, conflict.CreatedAt, conflict.RestoredAt);
        }
        finally
        {
            ServerSyncGate.Release();
        }
    }

    private async Task<SyncPushAck> MergeEntityAsync<T>(
        SyncRowEnvelope env,
        string clampedUpdatedAt,
        string effectiveDevice,
        string serverNowIso,
        Func<Task<T?>> findExisting,
        Action<T> addNew,
        CancellationToken ct,
        Action<T>? onApplied = null) where T : SyncEntity
    {
        var incoming = JsonSerializer.Deserialize<T>(env.Data.GetRawText(), JsonOpts)
                       ?? throw new ArgumentException($"Neispravni podaci za {env.Table}/{env.RowId}");

        var existing = await findExisting();
        if (existing == null)
        {
            var seq = await AllocateNextSeqAsync(ct);
            incoming.UpdatedAt = clampedUpdatedAt;
            incoming.UpdatedBy = effectiveDevice;
            incoming.IsDeleted = env.IsDeleted;
            incoming.ServerSeq = seq;
            incoming.Dirty = false;
            ClearNavigationProperties(incoming);
            addNew(incoming);
            onApplied?.Invoke(incoming);
            return new SyncPushAck(env.Table, env.RowId, "accepted", seq, null);
        }

        // Clean fast-forward: server_seq == base_seq
        if (existing.ServerSeq == env.BaseSeq)
        {
            var seq = await AllocateNextSeqAsync(ct);
            ApplyEntityFields(incoming, existing, clampedUpdatedAt, effectiveDevice, seq);
            onApplied?.Invoke(existing);
            return new SyncPushAck(env.Table, env.RowId, "accepted", seq, null);
        }

        // True conflict: server_seq != base_seq
        var incomingWins = IsIncomingNewer(clampedUpdatedAt, effectiveDevice, existing.UpdatedAt, existing.UpdatedBy);
        var existingJson = SerializeEntityWithoutNavs(existing);
        var incomingJson = env.Data.GetRawText();

        if (incomingWins)
        {
            var seq = await AllocateNextSeqAsync(ct);
            var conflictId = RecordConflict(env.Table, env.RowId, incomingJson, existingJson, effectiveDevice, existing.UpdatedBy, serverNowIso);
            ApplyEntityFields(incoming, existing, clampedUpdatedAt, effectiveDevice, seq);
            onApplied?.Invoke(existing);
            return new SyncPushAck(env.Table, env.RowId, "accepted", seq, conflictId);
        }
        else
        {
            var conflictId = RecordConflict(env.Table, env.RowId, existingJson, incomingJson, existing.UpdatedBy, effectiveDevice, serverNowIso);
            return new SyncPushAck(env.Table, env.RowId, "superseded", existing.ServerSeq, conflictId);
        }
    }

    private async Task<SyncPushAck> MergeItemCategoryAsync(
        SyncRowEnvelope env,
        string clampedUpdatedAt,
        string effectiveDevice,
        string serverNowIso,
        CancellationToken ct)
    {
        var incoming = JsonSerializer.Deserialize<ItemCategoryEntity>(env.Data.GetRawText(), JsonOpts)
                       ?? throw new ArgumentException($"Neispravni podaci za item_categories/{env.RowId}");

        var existing = await _db.ItemCategories.FirstOrDefaultAsync(
            x => x.ItemId == incoming.ItemId && x.CategoryId == incoming.CategoryId, ct);

        if (existing == null)
        {
            var seq = await AllocateNextSeqAsync(ct);
            incoming.UpdatedAt = clampedUpdatedAt;
            incoming.UpdatedBy = effectiveDevice;
            incoming.IsDeleted = env.IsDeleted;
            incoming.ServerSeq = seq;
            incoming.Dirty = false;
            _db.ItemCategories.Add(incoming);
            return new SyncPushAck(env.Table, env.RowId, "accepted", seq, null);
        }

        if (existing.ServerSeq == env.BaseSeq)
        {
            var seq = await AllocateNextSeqAsync(ct);
            existing.IsDeleted = env.IsDeleted;
            existing.UpdatedAt = clampedUpdatedAt;
            existing.UpdatedBy = effectiveDevice;
            existing.ServerSeq = seq;
            existing.Dirty = false;
            return new SyncPushAck(env.Table, env.RowId, "accepted", seq, null);
        }

        var incomingWins = IsIncomingNewer(clampedUpdatedAt, effectiveDevice, existing.UpdatedAt, existing.UpdatedBy);
        var existingJson = JsonSerializer.Serialize(existing, JsonOpts);
        if (incomingWins)
        {
            var seq = await AllocateNextSeqAsync(ct);
            var conflictId = RecordConflict(env.Table, env.RowId, env.Data.GetRawText(), existingJson, effectiveDevice, existing.UpdatedBy, serverNowIso);
            existing.IsDeleted = env.IsDeleted;
            existing.UpdatedAt = clampedUpdatedAt;
            existing.UpdatedBy = effectiveDevice;
            existing.ServerSeq = seq;
            existing.Dirty = false;
            return new SyncPushAck(env.Table, env.RowId, "accepted", seq, conflictId);
        }
        else
        {
            var conflictId = RecordConflict(env.Table, env.RowId, existingJson, env.Data.GetRawText(), existing.UpdatedBy, effectiveDevice, serverNowIso);
            return new SyncPushAck(env.Table, env.RowId, "superseded", existing.ServerSeq, conflictId);
        }
    }

    private async Task<SyncPushAck> ProcessVaultPushRowAsync(
        SyncRowEnvelope env,
        string clampedUpdatedAt,
        string effectiveDevice,
        string serverNowIso,
        CancellationToken ct)
    {
        if (env.Table == SyncTables.VaultMeta)
        {
            var incoming = JsonSerializer.Deserialize<VaultMetaRecord>(env.Data.GetRawText(), JsonOpts)!;
            var existing = await _vault.GetMetaAsync(ct);

            // Server rejects a second, different vault_meta (spec line 395)
            if (existing != null &&
                existing.ServerSeq != env.BaseSeq &&
                !string.Equals(existing.CreatedAt, incoming.CreatedAt, StringComparison.Ordinal) &&
                !string.Equals(existing.Salt, incoming.Salt, StringComparison.Ordinal))
            {
                return new SyncPushAck(env.Table, "vault", "rejected_vault_meta", existing.ServerSeq, null);
            }

            if (existing == null || existing.ServerSeq == env.BaseSeq ||
                IsIncomingNewer(clampedUpdatedAt, effectiveDevice, existing.UpdatedAt, existing.UpdatedBy))
            {
                var seq = await AllocateNextSeqAsync(ct);
                incoming.Id = "vault";
                incoming.UpdatedAt = clampedUpdatedAt;
                incoming.UpdatedBy = effectiveDevice;
                incoming.ServerSeq = seq;
                incoming.Dirty = false;
                await _vault.SaveMetaAsync(incoming, rejectDifferentExisting: false, ct);
                return new SyncPushAck(env.Table, "vault", "accepted", seq, null);
            }

            return new SyncPushAck(env.Table, "vault", "superseded", existing.ServerSeq, null);
        }
        else
        {
            var incoming = JsonSerializer.Deserialize<VaultItemCipherRecord>(env.Data.GetRawText(), JsonOpts)!;
            var all = await _vault.GetItemsAsync(includeDeleted: true, ct);
            var existing = all.FirstOrDefault(x => x.Id == incoming.Id);

            if (existing == null || existing.ServerSeq == env.BaseSeq)
            {
                var seq = await AllocateNextSeqAsync(ct);
                incoming.UpdatedAt = clampedUpdatedAt;
                incoming.UpdatedBy = effectiveDevice;
                incoming.IsDeleted = env.IsDeleted;
                incoming.ServerSeq = seq;
                incoming.Dirty = false;
                await _vault.UpsertItemAsync(incoming, ct);
                return new SyncPushAck(env.Table, incoming.Id, "accepted", seq, null);
            }

            var incomingWins = IsIncomingNewer(clampedUpdatedAt, effectiveDevice, existing.UpdatedAt, existing.UpdatedBy);
            var existingJson = JsonSerializer.Serialize(existing, JsonOpts);
            if (incomingWins)
            {
                var seq = await AllocateNextSeqAsync(ct);
                var conflictId = RecordConflict(env.Table, incoming.Id, env.Data.GetRawText(), existingJson, effectiveDevice, existing.UpdatedBy, serverNowIso);
                incoming.UpdatedAt = clampedUpdatedAt;
                incoming.UpdatedBy = effectiveDevice;
                incoming.IsDeleted = env.IsDeleted;
                incoming.ServerSeq = seq;
                incoming.Dirty = false;
                await _vault.UpsertItemAsync(incoming, ct);
                return new SyncPushAck(env.Table, incoming.Id, "accepted", seq, conflictId);
            }
            else
            {
                var conflictId = RecordConflict(env.Table, incoming.Id, existingJson, env.Data.GetRawText(), existing.UpdatedBy, effectiveDevice, serverNowIso);
                return new SyncPushAck(env.Table, incoming.Id, "superseded", existing.ServerSeq, conflictId);
            }
        }
    }

    private string RecordConflict(
        string table, string rowId, string winnerJson, string loserJson,
        string winnerDevice, string loserDevice, string createdAt)
    {
        var id = SidroIds.NewManualId();
        _db.ConflictLogs.Add(new ConflictLogEntity
        {
            Id = id,
            TableName = table,
            RowId = rowId,
            WinnerJson = winnerJson,
            LoserJson = loserJson,
            WinnerDevice = winnerDevice,
            LoserDevice = loserDevice,
            CreatedAt = createdAt,
            RestoredAt = null
        });
        return id;
    }

    private async Task<long> AllocateNextSeqAsync(CancellationToken ct)
    {
        var row = await _db.SyncSeqs.FirstOrDefaultAsync(x => x.Id == 1, ct);
        if (row == null)
        {
            row = new SyncSeqEntity { Id = 1, NextSeq = 2 };
            _db.SyncSeqs.Add(row);
            await _db.SaveChangesAsync(ct);
            return 1;
        }

        var allocated = row.NextSeq;
        row.NextSeq = allocated + 1;
        await _db.SaveChangesAsync(ct);
        return allocated;
    }

    private async Task<long> GetCurrentSeqAsync(CancellationToken ct)
    {
        var row = await _db.SyncSeqs.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1, ct);
        return Math.Max(0, (row?.NextSeq ?? 1) - 1);
    }

    public static string ClampTimestampToServerNow(string incomingUpdatedAt, DateTimeOffset serverNow)
    {
        if (DateTimeOffset.TryParse(incomingUpdatedAt, out var parsed))
        {
            return parsed > serverNow ? serverNow.ToString("O") : parsed.ToUniversalTime().ToString("O");
        }
        return serverNow.ToString("O");
    }

    public static bool IsIncomingNewer(string incomingAt, string incomingDevice, string existingAt, string existingDevice)
    {
        if (DateTimeOffset.TryParse(incomingAt, out var incDt) &&
            DateTimeOffset.TryParse(existingAt, out var exDt))
        {
            if (incDt > exDt) return true;
            if (incDt < exDt) return false;
            return string.CompareOrdinal(incomingDevice, existingDevice) > 0;
        }

        var cmp = string.CompareOrdinal(incomingAt, existingAt);
        if (cmp != 0) return cmp > 0;
        return string.CompareOrdinal(incomingDevice, existingDevice) > 0;
    }

    private static SyncRowEnvelope Wrap<T>(string table, string rowId, T entity) where T : SyncEntity
    {
        var json = JsonSerializer.Deserialize<JsonElement>(SerializeEntityWithoutNavs(entity));
        return new SyncRowEnvelope(table, rowId, entity.ServerSeq, entity.ServerSeq,
            entity.UpdatedAt, entity.UpdatedBy, entity.IsDeleted, json);
    }

    private static void ClearNavigationProperties(SyncEntity entity)
    {
        if (entity is ItemEntity item)
        {
            item.ItemCategories = [];
            item.Attachments = [];
        }
    }

    private static string SerializeEntityWithoutNavs(SyncEntity entity)
    {
        if (entity is ItemEntity item)
        {
            return JsonSerializer.Serialize(new
            {
                item.Id, item.ParentId, item.Title, item.Body, item.SourceType, item.SourceApp,
                item.SourceRef, item.SourceUrl, item.SenderName, item.SenderEmail, item.ReceivedAt,
                item.StatusId, item.Priority, item.DueOn, item.DueTime, item.AiAccess, item.AiAccessWhy,
                item.AiSummary, item.CreatedAt, item.UpdatedAt, item.UpdatedBy, item.IsDeleted, item.ServerSeq
            }, JsonOpts);
        }
        return JsonSerializer.Serialize<object>(entity, JsonOpts);
    }

    private static void ApplyEntityFields<T>(T src, T dst, string updatedAt, string updatedBy, long serverSeq) where T : SyncEntity
    {
        switch (src)
        {
            case StatusEntity s when dst is StatusEntity d:
                d.Name = s.Name; d.Color = s.Color; d.IsDefault = s.IsDefault; d.IsClosed = s.IsClosed; d.SortOrder = s.SortOrder;
                break;
            case CategoryEntity s when dst is CategoryEntity d:
                d.Name = s.Name; d.Color = s.Color; d.AllowAi = s.AllowAi; d.ParentId = s.ParentId; d.SortOrder = s.SortOrder;
                break;
            case ItemEntity s when dst is ItemEntity d:
                CopyItemFields(s, d, updatedAt, updatedBy, serverSeq);
                return;
            case AttachmentEntity s when dst is AttachmentEntity d:
                d.ItemId = s.ItemId; d.FileName = s.FileName; d.MimeType = s.MimeType; d.SizeBytes = s.SizeBytes;
                d.Sha256 = s.Sha256; d.TextState = s.TextState; d.ExtractedText = s.ExtractedText;
                break;
            case AiProposalEntity s when dst is AiProposalEntity d:
                d.ItemId = s.ItemId; d.Origin = s.Origin; d.Summary = s.Summary; d.CategoriesJson = s.CategoriesJson;
                d.Priority = s.Priority; d.DueOn = s.DueOn; d.SubtasksJson = s.SubtasksJson; d.State = s.State; d.DecidedAt = s.DecidedAt;
                break;
            case PrivacyRuleEntity s when dst is PrivacyRuleEntity d:
                d.MatchType = s.MatchType; d.Pattern = s.Pattern; d.AiAccess = s.AiAccess;
                break;
        }

        dst.IsDeleted = src.IsDeleted;
        dst.UpdatedAt = updatedAt;
        dst.UpdatedBy = updatedBy;
        dst.ServerSeq = serverSeq;
        dst.Dirty = false;
    }

    private static void CopyItemFields(ItemEntity s, ItemEntity d, string updatedAt, string updatedBy, long serverSeq)
    {
        d.ParentId = s.ParentId;
        d.Title = s.Title;
        d.Body = s.Body;
        d.SourceType = s.SourceType;
        d.SourceApp = s.SourceApp;
        d.SourceRef = s.SourceRef;
        d.SourceUrl = s.SourceUrl;
        d.SenderName = s.SenderName;
        d.SenderEmail = s.SenderEmail;
        d.ReceivedAt = s.ReceivedAt;
        d.StatusId = s.StatusId;
        d.Priority = s.Priority;
        d.DueOn = s.DueOn;
        d.DueTime = s.DueTime;
        d.AiAccess = s.AiAccess;
        d.AiAccessWhy = s.AiAccessWhy;
        d.AiSummary = s.AiSummary;
        d.IsDeleted = s.IsDeleted;
        d.UpdatedAt = updatedAt;
        d.UpdatedBy = updatedBy;
        d.ServerSeq = serverSeq;
        d.Dirty = false;
    }
}

public sealed class SchemaMismatchException(int clientVersion, int serverVersion)
    : Exception($"Verzija šeme klijenta ({clientVersion}) ne odgovara serveru ({serverVersion}). Ažuriraj aplikaciju.")
{
    public int ClientVersion { get; } = clientVersion;
    public int ServerVersion { get; } = serverVersion;
}
