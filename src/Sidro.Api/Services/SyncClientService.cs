using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sidro.Core;
using Sidro.Core.Entities;
using Sidro.Data;
using Sidro.Vault;

namespace Sidro.Api.Services;

/// <summary>
/// Client-side synchronization engine for laptop (Phase 7):
/// Always Push first -> then Pull -> then sync missing blobs.
/// Preserves locally dirty rows during Pull, clears dirty only if row wasn't modified mid-push,
/// and updates FTS5 inside the same Pull transaction (AC-06, AC-07).
/// </summary>
public sealed class SyncClientService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static readonly SemaphoreSlim SyncGate = new(1, 1);

    private readonly SidroDbContext _db;
    private readonly ItemRepository _items;
    private readonly ReferenceRepository _refs;
    private readonly BlobStore _blobs;
    private readonly VaultStore _vault;

    public SyncClientService(
        SidroDbContext db,
        ItemRepository items,
        ReferenceRepository refs,
        BlobStore blobs,
        VaultStore vault)
    {
        _db = db;
        _items = items;
        _refs = refs;
        _blobs = blobs;
        _vault = vault;
    }

    public async Task<SyncStatusDto> GetStatusAsync(string mode, CancellationToken ct = default)
    {
        var state = await _db.SyncStates.AsNoTracking().FirstOrDefaultAsync(x => x.Id == "local", ct);
        var settings = await _refs.GetSettingsAsync(ct);

        var pending = await _db.Statuses.CountAsync(x => x.Dirty, ct)
                    + await _db.Categories.CountAsync(x => x.Dirty, ct)
                    + await _db.Items.CountAsync(x => x.Dirty, ct)
                    + await _db.ItemCategories.CountAsync(x => x.Dirty, ct)
                    + await _db.Attachments.CountAsync(x => x.Dirty, ct)
                    + await _db.AiProposals.CountAsync(x => x.Dirty, ct)
                    + await _db.PrivacyRules.CountAsync(x => x.Dirty, ct);

        var vMeta = await _vault.GetMetaAsync(ct);
        if (vMeta?.Dirty == true) pending++;
        var vItems = await _vault.GetItemsAsync(includeDeleted: true, ct);
        pending += vItems.Count(x => x.Dirty);

        var presentHashes = (await _db.BlobStates.AsNoTracking().Where(b => b.Present).Select(b => b.Sha256).ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var neededHashes = await _db.Attachments.AsNoTracking()
            .Where(a => !a.IsDeleted)
            .Select(a => a.Sha256)
            .Distinct()
            .ToListAsync(ct);
        var missingBlobs = neededHashes.Count(h => !presentHashes.Contains(h));

        var openConflicts = await _db.ConflictLogs.AsNoTracking().CountAsync(c => c.RestoredAt == null, ct);

        var hasServer = !string.IsNullOrWhiteSpace(state?.ServerUrl) &&
                        !string.IsNullOrWhiteSpace(settings.GetValueOrDefault("sync_device_token"));

        return new SyncStatusDto(
            Enabled: hasServer,
            Mode: hasServer ? "Synced" : mode,
            ServerUrl: state?.ServerUrl,
            DeviceId: state?.DeviceId ?? "local",
            LastPullSeq: state?.LastPullSeq ?? 0,
            PendingChanges: pending,
            MissingBlobs: missingBlobs,
            OpenConflicts: openConflicts,
            LastSyncAt: settings.GetValueOrDefault("last_sync_at"),
            LastError: settings.GetValueOrDefault("last_sync_error"));
    }

    public async Task ConfigureRemoteAsync(string? serverUrl, string? deviceToken, CancellationToken ct = default)
    {
        var state = await _db.SyncStates.FirstOrDefaultAsync(x => x.Id == "local", ct);
        if (state != null)
        {
            var normalized = string.IsNullOrWhiteSpace(serverUrl) ? null : serverUrl.Trim().TrimEnd('/');
            if (!string.Equals(state.ServerUrl, normalized, StringComparison.OrdinalIgnoreCase))
            {
                state.ServerUrl = normalized;
                state.LastPullSeq = 0; // Fresh sync when switching servers
            }
            await _db.SaveChangesAsync(ct);
        }

        if (deviceToken != null)
        {
            await _refs.SetSettingAsync("sync_device_token", deviceToken.Trim(), ct);
        }
        await _refs.SetSettingAsync("last_sync_error", "", ct);
    }

    public async Task<SyncRunSummary> SyncWithConfiguredServerAsync(CancellationToken ct = default)
    {
        var state = await _db.SyncStates.AsNoTracking().FirstOrDefaultAsync(x => x.Id == "local", ct);
        var settings = await _refs.GetSettingsAsync(ct);
        var serverUrl = state?.ServerUrl;
        var token = settings.GetValueOrDefault("sync_device_token");

        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("Sinhronizacija nije podešena (nedostaje adresa servera ili token uređaja).");

        using var http = new HttpClient { BaseAddress = new Uri(serverUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(30) };
        try
        {
            var summary = await SyncOnceAsync(http, token, ct);
            await _refs.SetSettingAsync("last_sync_at", SidroTime.UtcNow(), ct);
            await _refs.SetSettingAsync("last_sync_error", "", ct);
            return summary;
        }
        catch (Exception ex)
        {
            await _refs.SetSettingAsync("last_sync_error", ex.Message, ct);
            throw;
        }
    }

    /// <summary>
    /// Runs one complete sync cycle (Push -> Pull -> Blob sync) against an HttpClient pointing at the server.
    /// </summary>
    public async Task<SyncRunSummary> SyncOnceAsync(HttpClient http, string deviceToken, CancellationToken ct = default)
    {
        await SyncGate.WaitAsync(ct);
        try
        {
            var state = await _db.SyncStates.FirstOrDefaultAsync(x => x.Id == "local", ct)
                        ?? throw new InvalidOperationException("sync_state nije inicijalizovan.");

            int totalAccepted = 0, totalSuperseded = 0, totalPulled = 0;

            // 1. PUSH ALL DIRTY BATCHES FIRST
            while (true)
            {
                var (batch, snapshots) = await CollectDirtyBatchAsync(ct);
                if (batch.Count == 0) break;

                using var pushReq = new HttpRequestMessage(HttpMethod.Post, "api/sync/push");
                ApplyAuthHeaders(pushReq, deviceToken);
                pushReq.Content = JsonContent.Create(
                    new SyncPushRequest(SidroDatabaseInitializer.CurrentSchemaVersion, state.DeviceId, batch),
                    options: JsonOpts);

                using var pushRes = await http.SendAsync(pushReq, ct);
                if (pushRes.StatusCode == HttpStatusCode.Conflict)
                    throw new SchemaMismatchException(SidroDatabaseInitializer.CurrentSchemaVersion, -1);
                pushRes.EnsureSuccessStatusCode();

                var pushBody = (await pushRes.Content.ReadFromJsonAsync<SyncPushResponse>(JsonOpts, ct))!;
                await ApplyPushAcksAsync(pushBody.Results, snapshots, ct);

                totalAccepted += pushBody.Results.Count(r => r.Status == "accepted");
                totalSuperseded += pushBody.Results.Count(r => r.Status == "superseded");

                if (batch.Count < SyncServerService.MaxBatchSize)
                    break;
            }

            // 2. PULL ALL NEW ROWS IN ORDER
            var hasMore = true;
            while (hasMore)
            {
                var url = $"api/sync/pull?since={state.LastPullSeq}&limit={SyncServerService.MaxBatchSize}&schemaVersion={SidroDatabaseInitializer.CurrentSchemaVersion}";
                using var pullReq = new HttpRequestMessage(HttpMethod.Get, url);
                ApplyAuthHeaders(pullReq, deviceToken);

                using var pullRes = await http.SendAsync(pullReq, ct);
                if (pullRes.StatusCode == HttpStatusCode.Conflict)
                    throw new SchemaMismatchException(SidroDatabaseInitializer.CurrentSchemaVersion, -1);
                pullRes.EnsureSuccessStatusCode();

                var pullBody = (await pullRes.Content.ReadFromJsonAsync<SyncPullResponse>(JsonOpts, ct))!;
                if (pullBody.Rows.Count > 0)
                {
                    await ApplyPulledBatchAsync(pullBody.Rows, pullBody.NextSince, ct);
                    totalPulled += pullBody.Rows.Count;
                }
                else if (pullBody.NextSince > state.LastPullSeq)
                {
                    state.LastPullSeq = pullBody.NextSince;
                    await _db.SaveChangesAsync(ct);
                }

                // Refresh tracked sync_state
                await _db.Entry(state).ReloadAsync(ct);
                hasMore = pullBody.HasMore;
            }

            // 3. SYNC BLOBS (upload local blobs missing on server, download server blobs missing locally)
            var (uploaded, downloaded) = await SyncBlobsAsync(http, deviceToken, ct);

            return new SyncRunSummary(totalAccepted, totalSuperseded, totalPulled, uploaded, downloaded, state.LastPullSeq);
        }
        finally
        {
            SyncGate.Release();
        }
    }

    private async Task<(List<SyncRowEnvelope> Batch, Dictionary<string, string> UpdatedAtSnapshots)> CollectDirtyBatchAsync(CancellationToken ct)
    {
        var batch = new List<SyncRowEnvelope>();
        var snapshots = new Dictionary<string, string>(StringComparer.Ordinal);

        void Add<T>(string table, string rowId, T entity) where T : SyncEntity
        {
            if (batch.Count >= SyncServerService.MaxBatchSize) return;
            var json = SerializeEntityClean(entity);
            batch.Add(new SyncRowEnvelope(table, rowId, entity.ServerSeq, null, entity.UpdatedAt, entity.UpdatedBy, entity.IsDeleted, json));
            snapshots[$"{table}:{rowId}"] = entity.UpdatedAt;
        }

        foreach (var x in await _db.Statuses.AsNoTracking().Where(e => e.Dirty).ToListAsync(ct)) Add(SyncTables.Statuses, x.Id, x);
        foreach (var x in await _db.Categories.AsNoTracking().Where(e => e.Dirty).ToListAsync(ct)) Add(SyncTables.Categories, x.Id, x);
        foreach (var x in await _db.Items.AsNoTracking().Where(e => e.Dirty).ToListAsync(ct)) Add(SyncTables.Items, x.Id, x);
        foreach (var x in await _db.ItemCategories.AsNoTracking().Where(e => e.Dirty).ToListAsync(ct)) Add(SyncTables.ItemCategories, $"{x.ItemId}|{x.CategoryId}", x);
        foreach (var x in await _db.Attachments.AsNoTracking().Where(e => e.Dirty).ToListAsync(ct)) Add(SyncTables.Attachments, x.Id, x);
        foreach (var x in await _db.AiProposals.AsNoTracking().Where(e => e.Dirty).ToListAsync(ct)) Add(SyncTables.AiProposals, x.Id, x);
        foreach (var x in await _db.PrivacyRules.AsNoTracking().Where(e => e.Dirty).ToListAsync(ct)) Add(SyncTables.PrivacyRules, x.Id, x);

        var vMeta = await _vault.GetMetaAsync(ct);
        if (vMeta?.Dirty == true && batch.Count < SyncServerService.MaxBatchSize)
        {
            batch.Add(new SyncRowEnvelope(SyncTables.VaultMeta, "vault", vMeta.ServerSeq, null, vMeta.UpdatedAt, vMeta.UpdatedBy, vMeta.IsDeleted,
                JsonSerializer.SerializeToElement(vMeta, JsonOpts)));
            snapshots[$"{SyncTables.VaultMeta}:vault"] = vMeta.UpdatedAt;
        }

        var vItems = await _vault.GetItemsAsync(includeDeleted: true, ct);
        foreach (var vi in vItems.Where(x => x.Dirty))
        {
            if (batch.Count >= SyncServerService.MaxBatchSize) break;
            batch.Add(new SyncRowEnvelope(SyncTables.VaultItems, vi.Id, vi.ServerSeq, null, vi.UpdatedAt, vi.UpdatedBy, vi.IsDeleted,
                JsonSerializer.SerializeToElement(vi, JsonOpts)));
            snapshots[$"{SyncTables.VaultItems}:{vi.Id}"] = vi.UpdatedAt;
        }

        return (batch, snapshots);
    }

    private async Task ApplyPushAcksAsync(
        IReadOnlyList<SyncPushAck> acks,
        Dictionary<string, string> snapshots,
        CancellationToken ct)
    {
        foreach (var ack in acks)
        {
            var snapKey = $"{ack.Table}:{ack.RowId}";
            snapshots.TryGetValue(snapKey, out var expectedUpdatedAt);

            if (ack.Table == SyncTables.VaultMeta)
            {
                var vm = await _vault.GetMetaAsync(ct);
                if (vm != null && vm.UpdatedAt == expectedUpdatedAt)
                {
                    if (ack.Status == "accepted") vm.ServerSeq = ack.ServerSeq;
                    vm.Dirty = false;
                    await _vault.SaveMetaAsync(vm, rejectDifferentExisting: false, ct);
                }
                continue;
            }

            if (ack.Table == SyncTables.VaultItems)
            {
                var all = await _vault.GetItemsAsync(includeDeleted: true, ct);
                var vi = all.FirstOrDefault(x => x.Id == ack.RowId);
                if (vi != null && vi.UpdatedAt == expectedUpdatedAt)
                {
                    if (ack.Status == "accepted") vi.ServerSeq = ack.ServerSeq;
                    vi.Dirty = false;
                    await _vault.UpsertItemAsync(vi, ct);
                }
                continue;
            }

            SyncEntity? entity = ack.Table switch
            {
                SyncTables.Statuses => await _db.Statuses.FirstOrDefaultAsync(x => x.Id == ack.RowId, ct),
                SyncTables.Categories => await _db.Categories.FirstOrDefaultAsync(x => x.Id == ack.RowId, ct),
                SyncTables.Items => await _db.Items.FirstOrDefaultAsync(x => x.Id == ack.RowId, ct),
                SyncTables.ItemCategories => await FindItemCategoryAsync(ack.RowId, ct),
                SyncTables.Attachments => await _db.Attachments.FirstOrDefaultAsync(x => x.Id == ack.RowId, ct),
                SyncTables.AiProposals => await _db.AiProposals.FirstOrDefaultAsync(x => x.Id == ack.RowId, ct),
                SyncTables.PrivacyRules => await _db.PrivacyRules.FirstOrDefaultAsync(x => x.Id == ack.RowId, ct),
                _ => null
            };

            if (entity == null) continue;

            // Spec rule: clear dirty ONLY if the row was NOT edited locally while push was in-flight
            if (ack.Status == "accepted" && entity.UpdatedAt == expectedUpdatedAt)
            {
                entity.ServerSeq = ack.ServerSeq;
                entity.Dirty = false;
            }
            else if (ack.Status == "superseded" && entity.UpdatedAt == expectedUpdatedAt)
            {
                entity.Dirty = false;
            }
        }

        await _db.SaveChangesAsync(ct);
    }

    private async Task ApplyPulledBatchAsync(IReadOnlyList<SyncRowEnvelope> rows, long nextSince, CancellationToken ct)
    {
        var ftsToRebuild = new HashSet<string>(StringComparer.Ordinal);

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        await _db.Database.ExecuteSqlRawAsync("PRAGMA defer_foreign_keys = ON;", ct);

        foreach (var env in rows)
        {
            if (env.Table == SyncTables.VaultMeta)
            {
                var incoming = JsonSerializer.Deserialize<VaultMetaRecord>(env.Data.GetRawText(), JsonOpts)!;
                var local = await _vault.GetMetaAsync(ct);
                if (local?.Dirty == true) continue;
                incoming.ServerSeq = env.ServerSeq;
                incoming.Dirty = false;
                await _vault.SaveMetaAsync(incoming, rejectDifferentExisting: false, ct);
                continue;
            }

            if (env.Table == SyncTables.VaultItems)
            {
                var incoming = JsonSerializer.Deserialize<VaultItemCipherRecord>(env.Data.GetRawText(), JsonOpts)!;
                var all = await _vault.GetItemsAsync(includeDeleted: true, ct);
                var local = all.FirstOrDefault(x => x.Id == incoming.Id);
                if (local?.Dirty == true) continue;
                incoming.ServerSeq = env.ServerSeq;
                incoming.Dirty = false;
                await _vault.UpsertItemAsync(incoming, ct);
                continue;
            }

            switch (env.Table)
            {
                case SyncTables.Statuses:
                    await ApplyPulledEntityAsync(env, () => _db.Statuses.FirstOrDefaultAsync(x => x.Id == env.RowId, ct), e => _db.Statuses.Add(e), ct);
                    break;
                case SyncTables.Categories:
                    await ApplyPulledEntityAsync(env, () => _db.Categories.FirstOrDefaultAsync(x => x.Id == env.RowId, ct), e => _db.Categories.Add(e), ct);
                    break;
                case SyncTables.Items:
                    await ApplyPulledEntityAsync(env, () => _db.Items.FirstOrDefaultAsync(x => x.Id == env.RowId, ct), e => _db.Items.Add(e), ct,
                        e => ftsToRebuild.Add(e.Id));
                    break;
                case SyncTables.ItemCategories:
                {
                    var inc = JsonSerializer.Deserialize<ItemCategoryEntity>(env.Data.GetRawText(), JsonOpts)!;
                    var existing = await _db.ItemCategories.FirstOrDefaultAsync(x => x.ItemId == inc.ItemId && x.CategoryId == inc.CategoryId, ct);
                    if (existing?.Dirty == true) break;
                    if (existing == null)
                    {
                        inc.ServerSeq = env.ServerSeq;
                        inc.Dirty = false;
                        _db.ItemCategories.Add(inc);
                    }
                    else
                    {
                        existing.IsDeleted = inc.IsDeleted;
                        existing.UpdatedAt = inc.UpdatedAt;
                        existing.UpdatedBy = inc.UpdatedBy;
                        existing.ServerSeq = env.ServerSeq;
                        existing.Dirty = false;
                    }
                    break;
                }
                case SyncTables.Attachments:
                    await ApplyPulledEntityAsync(env, () => _db.Attachments.FirstOrDefaultAsync(x => x.Id == env.RowId, ct), e => _db.Attachments.Add(e), ct,
                        e => ftsToRebuild.Add(e.ItemId));
                    break;
                case SyncTables.AiProposals:
                    await ApplyPulledEntityAsync(env, () => _db.AiProposals.FirstOrDefaultAsync(x => x.Id == env.RowId, ct), e => _db.AiProposals.Add(e), ct);
                    break;
                case SyncTables.PrivacyRules:
                    await ApplyPulledEntityAsync(env, () => _db.PrivacyRules.FirstOrDefaultAsync(x => x.Id == env.RowId, ct), e => _db.PrivacyRules.Add(e), ct);
                    break;
            }
        }

        var state = await _db.SyncStates.FirstAsync(x => x.Id == "local", ct);
        if (nextSince > state.LastPullSeq)
            state.LastPullSeq = nextSince;

        await _db.SaveChangesAsync(ct);

        foreach (var itemId in ftsToRebuild)
        {
            await _items.UpsertFtsRowAsync(itemId, ct);
        }

        await tx.CommitAsync(ct);
    }

    private async Task ApplyPulledEntityAsync<T>(
        SyncRowEnvelope env,
        Func<Task<T?>> findLocal,
        Action<T> addNew,
        CancellationToken ct,
        Action<T>? onApplied = null) where T : SyncEntity
    {
        var incoming = JsonSerializer.Deserialize<T>(env.Data.GetRawText(), JsonOpts)!;
        var local = await findLocal();

        // Spec rule: skip locally dirty rows so next push resolves via server
        if (local?.Dirty == true)
            return;

        if (local == null)
        {
            if (incoming is ItemEntity it) { it.ItemCategories = []; it.Attachments = []; }
            incoming.ServerSeq = env.ServerSeq;
            incoming.Dirty = false;
            addNew(incoming);
            onApplied?.Invoke(incoming);
            return;
        }

        CopyAllFields(incoming, local, env.ServerSeq);
        onApplied?.Invoke(local);
    }

    private async Task<(int Uploaded, int Downloaded)> SyncBlobsAsync(HttpClient http, string deviceToken, CancellationToken ct)
    {
        int uploaded = 0, downloaded = 0;

        // Upload local blobs
        var localPresent = await _db.BlobStates.AsNoTracking().Where(b => b.Present).ToListAsync(ct);
        foreach (var b in localPresent)
        {
            using var headReq = new HttpRequestMessage(HttpMethod.Head, $"api/blobs/{b.Sha256}");
            ApplyAuthHeaders(headReq, deviceToken);
            using var headRes = await http.SendAsync(headReq, ct);
            if (headRes.IsSuccessStatusCode) continue;

            var stream = _blobs.OpenRead(b.Sha256);
            if (stream == null) continue;
            await using (stream)
            {
                using var putReq = new HttpRequestMessage(HttpMethod.Put, $"api/blobs/{b.Sha256}")
                {
                    Content = new StreamContent(stream)
                };
                putReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                ApplyAuthHeaders(putReq, deviceToken);
                using var putRes = await http.SendAsync(putReq, ct);
                if (putRes.IsSuccessStatusCode) uploaded++;
            }
        }

        // Download blobs referenced by attachments that aren't locally present
        var presentSet = localPresent.Select(x => x.Sha256).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var needed = await _db.Attachments.AsNoTracking()
            .Where(a => !a.IsDeleted)
            .Select(a => a.Sha256)
            .Distinct()
            .ToListAsync(ct);

        foreach (var sha in needed.Where(h => !presentSet.Contains(h)))
        {
            using var getReq = new HttpRequestMessage(HttpMethod.Get, $"api/blobs/{sha}");
            ApplyAuthHeaders(getReq, deviceToken);
            using var getRes = await http.SendAsync(getReq, ct);
            if (!getRes.IsSuccessStatusCode) continue;

            var bytes = await getRes.Content.ReadAsByteArrayAsync(ct);
            var (storedSha, _) = await _blobs.SaveAsync(bytes, ct);
            if (!string.Equals(storedSha, sha, StringComparison.OrdinalIgnoreCase)) continue;

            var existingState = await _db.BlobStates.FirstOrDefaultAsync(x => x.Sha256 == sha, ct);
            if (existingState == null)
            {
                _db.BlobStates.Add(new BlobStateEntity { Sha256 = sha, Present = true, SizeBytes = bytes.Length, UpdatedAt = SidroTime.UtcNow() });
            }
            else
            {
                existingState.Present = true;
                existingState.SizeBytes = bytes.Length;
                existingState.UpdatedAt = SidroTime.UtcNow();
            }
            await _db.SaveChangesAsync(ct);
            downloaded++;
        }

        return (uploaded, downloaded);
    }

    private async Task<ItemCategoryEntity?> FindItemCategoryAsync(string compositeRowId, CancellationToken ct)
    {
        var parts = compositeRowId.Split('|', 2);
        if (parts.Length != 2) return null;
        return await _db.ItemCategories.FirstOrDefaultAsync(x => x.ItemId == parts[0] && x.CategoryId == parts[1], ct);
    }

    private static void ApplyAuthHeaders(HttpRequestMessage req, string token)
    {
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("X-Sidro-Client", "sync-client");
    }

    private static JsonElement SerializeEntityClean(SyncEntity entity)
    {
        if (entity is ItemEntity item)
        {
            return JsonSerializer.SerializeToElement(new
            {
                item.Id, item.ParentId, item.Title, item.Body, item.SourceType, item.SourceApp,
                item.SourceRef, item.SourceUrl, item.SenderName, item.SenderEmail, item.ReceivedAt,
                item.StatusId, item.Priority, item.DueOn, item.DueTime, item.AiAccess, item.AiAccessWhy,
                item.AiSummary, item.CreatedAt, item.UpdatedAt, item.UpdatedBy, item.IsDeleted, item.ServerSeq
            }, JsonOpts);
        }
        return JsonSerializer.SerializeToElement<object>(entity, JsonOpts);
    }

    private static void CopyAllFields<T>(T src, T dst, long? serverSeq) where T : SyncEntity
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
                d.ParentId = s.ParentId; d.Title = s.Title; d.Body = s.Body; d.SourceType = s.SourceType; d.SourceApp = s.SourceApp;
                d.SourceRef = s.SourceRef; d.SourceUrl = s.SourceUrl; d.SenderName = s.SenderName; d.SenderEmail = s.SenderEmail;
                d.ReceivedAt = s.ReceivedAt; d.StatusId = s.StatusId; d.Priority = s.Priority; d.DueOn = s.DueOn; d.DueTime = s.DueTime;
                d.AiAccess = s.AiAccess; d.AiAccessWhy = s.AiAccessWhy; d.AiSummary = s.AiSummary;
                break;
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
        dst.UpdatedAt = src.UpdatedAt;
        dst.UpdatedBy = src.UpdatedBy;
        dst.ServerSeq = serverSeq;
        dst.Dirty = false;
    }
}

/// <summary>
/// Periodic 60-second background sync worker on laptop when a remote Sidro server is configured.
/// </summary>
public sealed class SyncBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SyncBackgroundService> _logger;

    public SyncBackgroundService(IServiceScopeFactory scopeFactory, ILogger<SyncBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var client = scope.ServiceProvider.GetRequiredService<SyncClientService>();
                var status = await client.GetStatusAsync("Standalone", stoppingToken);
                if (status.Enabled)
                {
                    await client.SyncWithConfiguredServerAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Pozadinska sinhronizacija nije uspjela u ovom ciklusu.");
            }

            await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken);
        }
    }
}
