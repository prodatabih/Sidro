using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sidro.Core;
using Sidro.Core.Entities;
using Sidro.Data.Models;

namespace Sidro.Data;

public sealed class ItemRepository
{
    private readonly SidroDbContext _db;

    public ItemRepository(SidroDbContext db)
    {
        _db = db;
    }

    private async Task<string> GetDeviceIdAsync(CancellationToken ct)
    {
        var state = await _db.SyncStates.AsNoTracking().FirstOrDefaultAsync(x => x.Id == "local", ct);
        return state?.DeviceId ?? "local";
    }

    private async Task<PrivacyDefaults> GetPrivacyDefaultsAsync(CancellationToken ct)
    {
        var settings = await _db.Settings.AsNoTracking()
            .Where(s => s.Key == "ai_default_manual" || s.Key == "ai_default_email" || s.Key == "ai_default_pdf")
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);

        return new PrivacyDefaults(
            ManualDefault: settings.GetValueOrDefault("ai_default_manual", AiAccessValues.Allow),
            EmailDefault: settings.GetValueOrDefault("ai_default_email", AiAccessValues.Allow),
            PdfDefault: settings.GetValueOrDefault("ai_default_pdf", AiAccessValues.Allow));
    }

    public async Task<string> GetDefaultStatusIdAsync(CancellationToken ct)
    {
        var def = await _db.Statuses.AsNoTracking()
            .Where(s => !s.IsDeleted && s.IsDefault)
            .OrderBy(s => s.SortOrder)
            .Select(s => s.Id)
            .FirstOrDefaultAsync(ct);

        if (!string.IsNullOrEmpty(def))
            return def;

        return await _db.Statuses.AsNoTracking()
            .Where(s => !s.IsDeleted)
            .OrderBy(s => s.SortOrder)
            .Select(s => s.Id)
            .FirstAsync(ct);
    }

    public async Task<(ItemDetailDto? Item, bool OpenVault)> CreateAsync(CreateItemInput input, CancellationToken ct = default)
    {
        var categories = await _db.Categories.AsNoTracking()
            .Where(c => !c.IsDeleted)
            .Select(c => new CategoryLookup(c.Id, c.Name))
            .ToListAsync(ct);

        string title;
        string body = input.Body ?? string.Empty;
        string? dueOn = input.DueOn;
        string? dueTime = input.DueTime;
        int priority = input.Priority ?? 2;
        bool isPrivate = input.IsPrivate;
        var categoryIds = new HashSet<string>(input.CategoryIds ?? [], StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(input.RawLine))
        {
            var parsed = QuickCaptureParser.Parse(input.RawLine, categories);
            if (parsed.OpenVault)
            {
                return (null, true);
            }

            title = !string.IsNullOrWhiteSpace(input.Title) ? input.Title.Trim() : parsed.Title;
            dueOn ??= parsed.DueOn;
            dueTime ??= parsed.DueTime;
            if (!input.Priority.HasValue) priority = parsed.Priority;
            isPrivate = isPrivate || parsed.IsPrivate;
            foreach (var cid in parsed.CategoryIds)
                categoryIds.Add(cid);
        }
        else
        {
            title = (input.Title ?? string.Empty).Trim();
        }

        if (string.IsNullOrWhiteSpace(title))
            throw new ArgumentException("Naslov stavke ne može biti prazan.");

        priority = Math.Clamp(priority, 1, 3);
        var now = SidroTime.UtcNow();
        var deviceId = await GetDeviceIdAsync(ct);
        var statusId = !string.IsNullOrWhiteSpace(input.StatusId)
            ? input.StatusId!
            : await GetDefaultStatusIdAsync(ct);

        var sourceType = input.SourceType ?? SourceTypes.Manual;
        var rules = await _db.PrivacyRules.AsNoTracking().Where(r => !r.IsDeleted).ToListAsync(ct);
        var defaults = await GetPrivacyDefaultsAsync(ct);
        var privacy = PrivacyEvaluator.Evaluate(isPrivate, sourceType, null, title, rules, defaults);

        var item = new ItemEntity
        {
            Id = SidroIds.NewManualId(),
            ParentId = string.IsNullOrWhiteSpace(input.ParentId) ? null : input.ParentId,
            Title = title,
            Body = body,
            SourceType = sourceType,
            SourceApp = input.SourceApp ?? SourceApps.Web,
            StatusId = statusId,
            Priority = priority,
            DueOn = dueOn,
            DueTime = dueTime,
            AiAccess = privacy.AiAccess,
            AiAccessWhy = privacy.Why,
            CreatedAt = now,
            UpdatedAt = now,
            UpdatedBy = deviceId,
            IsDeleted = false,
            Dirty = true
        };

        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        _db.Items.Add(item);

        // Validate category IDs against existing active categories
        var validCatSet = categories.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var catId in categoryIds.Where(validCatSet.Contains))
        {
            _db.ItemCategories.Add(new ItemCategoryEntity
            {
                ItemId = item.Id,
                CategoryId = catId,
                UpdatedAt = now,
                UpdatedBy = deviceId,
                IsDeleted = false,
                Dirty = true
            });
        }

        await _db.SaveChangesAsync(ct);
        await UpsertFtsRowAsync(item.Id, ct);
        await tx.CommitAsync(ct);

        var detail = await GetDetailAsync(item.Id, ct);
        return (detail!, false);
    }

    public async Task<IngestResult> UpsertIngestedAsync(IngestItemInput input, CancellationToken ct = default)
    {
        var now = SidroTime.UtcNow();
        var deviceId = await GetDeviceIdAsync(ct);

        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        var existing = await _db.Items
            .FirstOrDefaultAsync(i => i.Id == input.Id || (i.SourceRef != null && i.SourceRef == input.SourceRef), ct);

        if (existing != null)
        {
            var wasDeleted = existing.IsDeleted;
            if (wasDeleted)
            {
                existing.IsDeleted = false;
                existing.UpdatedAt = now;
                existing.UpdatedBy = deviceId;
                existing.Dirty = true;
            }

            // Ensure any missing attachments from this ingest are also added (e.g. upgrade from email-json fallback to full .eml)
            var existingAttIds = await _db.Attachments
                .Where(a => a.ItemId == existing.Id)
                .Select(a => a.Id)
                .ToListAsync(ct);
            var existingAttSet = existingAttIds.ToHashSet(StringComparer.Ordinal);
            var addedAtts = 0;

            foreach (var att in input.Attachments)
            {
                var attId = SidroIds.ForAttachment(existing.Id, att.Sha256);
                if (!existingAttSet.Add(attId))
                    continue;

                var textState = att.NeedsTextExtraction ? AttachmentTextStates.Pending : AttachmentTextStates.None;
                _db.Attachments.Add(new AttachmentEntity
                {
                    Id = attId,
                    ItemId = existing.Id,
                    FileName = att.FileName,
                    MimeType = att.MimeType,
                    SizeBytes = att.SizeBytes,
                    Sha256 = att.Sha256,
                    TextState = textState,
                    ExtractedText = string.Empty,
                    CreatedAt = now,
                    UpdatedAt = now,
                    UpdatedBy = deviceId,
                    IsDeleted = false,
                    Dirty = true
                });

                await UpsertBlobStateAsync(att.Sha256, att.SizeBytes, now, ct);

                if (att.NeedsTextExtraction)
                {
                    await EnqueueOcrAsync(attId, existing.Id, att.Sha256, att.MimeType, now, ct);
                }

                addedAtts++;
            }

            if (wasDeleted || addedAtts > 0)
            {
                await _db.SaveChangesAsync(ct);
                await UpsertFtsRowAsync(existing.Id, ct);
            }

            await tx.CommitAsync(ct);
            var existingDetail = await GetDetailAsync(existing.Id, ct);
            return new IngestResult(existingDetail!, Duplicate: !wasDeleted, Restored: wasDeleted, AttachmentsAdded: addedAtts);
        }

        var statusId = await GetDefaultStatusIdAsync(ct);
        var rules = await _db.PrivacyRules.AsNoTracking().Where(r => !r.IsDeleted).ToListAsync(ct);
        var defaults = await GetPrivacyDefaultsAsync(ct);
        var privacy = PrivacyEvaluator.Evaluate(
            input.IsPrivate,
            input.SourceType,
            input.SenderEmail,
            input.Title,
            rules,
            defaults);

        var item = new ItemEntity
        {
            Id = input.Id,
            Title = string.IsNullOrWhiteSpace(input.Title) ? "(Bez naslova)" : input.Title.Trim(),
            Body = input.Body ?? string.Empty,
            SourceType = input.SourceType,
            SourceApp = input.SourceApp,
            SourceRef = input.SourceRef,
            SourceUrl = input.SourceUrl,
            SenderName = input.SenderName,
            SenderEmail = input.SenderEmail,
            ReceivedAt = input.ReceivedAt,
            StatusId = statusId,
            Priority = 2,
            AiAccess = privacy.AiAccess,
            AiAccessWhy = privacy.Why,
            CreatedAt = now,
            UpdatedAt = now,
            UpdatedBy = deviceId,
            IsDeleted = false,
            Dirty = true
        };

        _db.Items.Add(item);

        var addedCount = 0;
        var seenAttIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var att in input.Attachments)
        {
            var attId = SidroIds.ForAttachment(item.Id, att.Sha256);
            if (!seenAttIds.Add(attId))
                continue;

            var textState = att.NeedsTextExtraction ? AttachmentTextStates.Pending : AttachmentTextStates.None;
            _db.Attachments.Add(new AttachmentEntity
            {
                Id = attId,
                ItemId = item.Id,
                FileName = att.FileName,
                MimeType = att.MimeType,
                SizeBytes = att.SizeBytes,
                Sha256 = att.Sha256,
                TextState = textState,
                ExtractedText = string.Empty,
                CreatedAt = now,
                UpdatedAt = now,
                UpdatedBy = deviceId,
                IsDeleted = false,
                Dirty = true
            });

            await UpsertBlobStateAsync(att.Sha256, att.SizeBytes, now, ct);

            if (att.NeedsTextExtraction)
            {
                await EnqueueOcrAsync(attId, item.Id, att.Sha256, att.MimeType, now, ct);
            }

            addedCount++;
        }

        await _db.SaveChangesAsync(ct);
        await UpsertFtsRowAsync(item.Id, ct);
        await tx.CommitAsync(ct);

        var detail = await GetDetailAsync(item.Id, ct);
        return new IngestResult(detail!, Duplicate: false, Restored: false, AttachmentsAdded: addedCount);
    }

    public async Task<ItemDetailDto?> UpdateAsync(string id, UpdateItemInput input, CancellationToken ct = default)
    {
        var item = await _db.Items.FirstOrDefaultAsync(i => i.Id == id && !i.IsDeleted, ct);
        if (item == null)
            return null;

        var now = SidroTime.UtcNow();
        var deviceId = await GetDeviceIdAsync(ct);

        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        if (input.Title != null)
        {
            var trimmed = input.Title.Trim();
            if (string.IsNullOrEmpty(trimmed))
                throw new ArgumentException("Naslov stavke ne može biti prazan.");
            item.Title = trimmed;
        }

        if (input.Body != null) item.Body = input.Body;
        if (!string.IsNullOrWhiteSpace(input.StatusId)) item.StatusId = input.StatusId;
        if (input.Priority.HasValue) item.Priority = Math.Clamp(input.Priority.Value, 1, 3);

        if (input.ClearDueOn)
        {
            item.DueOn = null;
            item.DueTime = null;
        }
        else if (input.DueOn != null)
        {
            item.DueOn = string.IsNullOrWhiteSpace(input.DueOn) ? null : input.DueOn.Trim();
        }

        if (input.ClearDueTime)
        {
            item.DueTime = null;
        }
        else if (input.DueTime != null)
        {
            item.DueTime = string.IsNullOrWhiteSpace(input.DueTime) ? null : input.DueTime.Trim();
        }

        if (input.AiAccess is AiAccessValues.Allow or AiAccessValues.Deny)
        {
            item.AiAccess = input.AiAccess;
            item.AiAccessWhy = "manual";
        }

        if (input.CategoryIds != null)
        {
            var desiredSet = input.CategoryIds.ToHashSet(StringComparer.Ordinal);
            var existingLinks = await _db.ItemCategories
                .Where(ic => ic.ItemId == id)
                .ToListAsync(ct);

            foreach (var link in existingLinks)
            {
                if (desiredSet.Contains(link.CategoryId))
                {
                    if (link.IsDeleted)
                    {
                        link.IsDeleted = false;
                        link.UpdatedAt = now;
                        link.UpdatedBy = deviceId;
                        link.Dirty = true;
                    }
                    desiredSet.Remove(link.CategoryId);
                }
                else if (!link.IsDeleted)
                {
                    // Soft-delete category removal per AC-08 so removal syncs across devices
                    link.IsDeleted = true;
                    link.UpdatedAt = now;
                    link.UpdatedBy = deviceId;
                    link.Dirty = true;
                }
            }

            foreach (var newCatId in desiredSet)
            {
                _db.ItemCategories.Add(new ItemCategoryEntity
                {
                    ItemId = id,
                    CategoryId = newCatId,
                    UpdatedAt = now,
                    UpdatedBy = deviceId,
                    IsDeleted = false,
                    Dirty = true
                });
            }
        }

        item.UpdatedAt = now;
        item.UpdatedBy = deviceId;
        item.Dirty = true;

        await _db.SaveChangesAsync(ct);
        await UpsertFtsRowAsync(item.Id, ct);
        await tx.CommitAsync(ct);

        return await GetDetailAsync(id, ct);
    }

    public async Task<bool> SoftDeleteAsync(string id, CancellationToken ct = default)
    {
        var item = await _db.Items.FirstOrDefaultAsync(i => i.Id == id && !i.IsDeleted, ct);
        if (item == null)
            return false;

        var now = SidroTime.UtcNow();
        var deviceId = await GetDeviceIdAsync(ct);

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        item.IsDeleted = true;
        item.UpdatedAt = now;
        item.UpdatedBy = deviceId;
        item.Dirty = true;

        await _db.SaveChangesAsync(ct);
        await DeleteFtsRowAsync(id, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<ItemDetailDto?> RestoreAsync(string id, CancellationToken ct = default)
    {
        var item = await _db.Items.FirstOrDefaultAsync(i => i.Id == id, ct);
        if (item == null)
            return null;

        var now = SidroTime.UtcNow();
        var deviceId = await GetDeviceIdAsync(ct);

        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        item.IsDeleted = false;
        item.UpdatedAt = now;
        item.UpdatedBy = deviceId;
        item.Dirty = true;

        await _db.SaveChangesAsync(ct);
        await UpsertFtsRowAsync(id, ct);
        await tx.CommitAsync(ct);

        return await GetDetailAsync(id, ct);
    }

    public async Task UpdateAttachmentTextAsync(
        string attachmentId,
        string textState,
        string extractedText,
        string? ocrError = null,
        CancellationToken ct = default)
    {
        var att = await _db.Attachments.FirstOrDefaultAsync(a => a.Id == attachmentId, ct);
        if (att == null)
            return;

        var now = SidroTime.UtcNow();
        var deviceId = await GetDeviceIdAsync(ct);

        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        att.TextState = textState;
        att.ExtractedText = extractedText;
        att.UpdatedAt = now;
        att.UpdatedBy = deviceId;
        att.Dirty = true;

        var queueRow = await _db.OcrQueue.FirstOrDefaultAsync(q => q.AttachmentId == attachmentId, ct);
        if (queueRow != null)
        {
            queueRow.State = textState == AttachmentTextStates.Failed ? "failed" : "done";
            queueRow.LastError = ocrError;
            queueRow.UpdatedAt = now;
        }

        await _db.SaveChangesAsync(ct);
        await UpsertFtsRowAsync(att.ItemId, ct);
        await tx.CommitAsync(ct);
    }

    public async Task<ItemDetailDto?> GetDetailAsync(string id, CancellationToken ct = default)
    {
        var item = await _db.Items.AsNoTracking().FirstOrDefaultAsync(i => i.Id == id, ct);
        if (item == null)
            return null;

        var status = await _db.Statuses.AsNoTracking().FirstOrDefaultAsync(s => s.Id == item.StatusId, ct);

        var categories = await (
            from ic in _db.ItemCategories.AsNoTracking()
            join c in _db.Categories.AsNoTracking() on ic.CategoryId equals c.Id
            where ic.ItemId == id && !ic.IsDeleted && !c.IsDeleted
            orderby c.SortOrder, c.Name
            select new CategoryDto(c.Id, c.Name, c.Color, c.AllowAi, c.ParentId, c.SortOrder)
        ).ToListAsync(ct);

        var attachments = await _db.Attachments.AsNoTracking()
            .Where(a => a.ItemId == id && !a.IsDeleted)
            .OrderBy(a => a.CreatedAt)
            .Select(a => new AttachmentDto(
                a.Id, a.ItemId, a.FileName, a.MimeType, a.SizeBytes, a.Sha256,
                a.TextState, !string.IsNullOrEmpty(a.ExtractedText), a.CreatedAt))
            .ToListAsync(ct);

        var subtasks = await (
            from sub in _db.Items.AsNoTracking()
            join st in _db.Statuses.AsNoTracking() on sub.StatusId equals st.Id
            where sub.ParentId == id && !sub.IsDeleted
            orderby st.IsClosed, sub.Priority, sub.CreatedAt
            select new SubtaskDto(sub.Id, sub.Title, sub.StatusId, st.IsClosed, sub.DueOn, sub.DueTime, sub.Priority)
        ).ToListAsync(ct);

        var pendingProposal = await _db.AiProposals.AsNoTracking()
            .Where(p => p.ItemId == id && !p.IsDeleted && p.State == ProposalStates.Pending)
            .OrderByDescending(p => p.CreatedAt)
            .Select(p => new AiProposalDto(
                p.Id, p.ItemId, p.Origin, p.Summary, p.CategoriesJson,
                p.Priority, p.DueOn, p.SubtasksJson, p.State, p.DecidedAt, p.CreatedAt))
            .FirstOrDefaultAsync(ct);

        return new ItemDetailDto(
            Id: item.Id,
            ParentId: item.ParentId,
            Title: item.Title,
            Body: item.Body,
            SourceType: item.SourceType,
            SourceApp: item.SourceApp,
            SourceRef: item.SourceRef,
            SourceUrl: item.SourceUrl,
            SenderName: item.SenderName,
            SenderEmail: item.SenderEmail,
            ReceivedAt: item.ReceivedAt,
            StatusId: item.StatusId,
            StatusName: status?.Name ?? "Inbox",
            StatusColor: status?.Color ?? "#4A5568",
            IsClosed: status?.IsClosed ?? false,
            Priority: item.Priority,
            DueOn: item.DueOn,
            DueTime: item.DueTime,
            AiAccess: item.AiAccess,
            AiAccessWhy: item.AiAccessWhy,
            AiSummary: item.AiSummary,
            Categories: categories,
            Attachments: attachments,
            Subtasks: subtasks,
            PendingProposal: pendingProposal,
            CreatedAt: item.CreatedAt,
            UpdatedAt: item.UpdatedAt,
            IsDeleted: item.IsDeleted);
    }

    public async Task<PagedResult<ItemListEntryDto>> SearchAsync(ItemQueryFilter filter, CancellationToken ct = default)
    {
        var limit = Math.Clamp(filter.Limit, 1, 200);
        var ftsQuery = TextFolding.BuildFtsQuery(filter.Query);
        var hasSearch = !string.IsNullOrEmpty(ftsQuery);

        var today = SidroTime.LocalToday();
        var todayStr = SidroTime.FormatDate(today);
        var weekEndStr = SidroTime.FormatDate(today.AddDays(7));

        var conn = (SqliteConnection)_db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);

        var whereClauses = new List<string>();
        var parameters = new List<(string Name, object Value)>();

        if (!filter.IncludeDeleted)
            whereClauses.Add("i.is_deleted = 0");

        if (!filter.IncludeSubtasks)
            whereClauses.Add("i.parent_id IS NULL");

        if (!string.IsNullOrWhiteSpace(filter.StatusId))
        {
            whereClauses.Add("i.status_id = @statusId");
            parameters.Add(("@statusId", filter.StatusId!));
        }
        else if (!filter.IncludeClosed)
        {
            whereClauses.Add("s.is_closed = 0");
        }

        if (!string.IsNullOrWhiteSpace(filter.CategoryId))
        {
            whereClauses.Add("""
                EXISTS (
                    SELECT 1 FROM item_categories ic
                    WHERE ic.item_id = i.id AND ic.category_id = @categoryId AND ic.is_deleted = 0
                )
                """);
            parameters.Add(("@categoryId", filter.CategoryId!));
        }

        if (!string.IsNullOrWhiteSpace(filter.SourceType))
        {
            whereClauses.Add("i.source_type = @sourceType");
            parameters.Add(("@sourceType", filter.SourceType!));
        }

        switch (filter.Due?.ToLowerInvariant())
        {
            case "today":
                whereClauses.Add("i.due_on = @today");
                parameters.Add(("@today", todayStr));
                break;
            case "overdue":
                whereClauses.Add("i.due_on IS NOT NULL AND i.due_on < @today AND s.is_closed = 0");
                parameters.Add(("@today", todayStr));
                break;
            case "week":
                whereClauses.Add("i.due_on IS NOT NULL AND i.due_on >= @today AND i.due_on <= @weekEnd");
                parameters.Add(("@today", todayStr));
                parameters.Add(("@weekEnd", weekEndStr));
                break;
            case "none":
                whereClauses.Add("i.due_on IS NULL");
                break;
        }

        if (filter.HasAttachment == true)
        {
            whereClauses.Add("EXISTS (SELECT 1 FROM attachments a WHERE a.item_id = i.id AND a.is_deleted = 0)");
        }

        if (filter.HasPendingProposal == true)
        {
            whereClauses.Add("EXISTS (SELECT 1 FROM ai_proposals p WHERE p.item_id = i.id AND p.is_deleted = 0 AND p.state = 'pending')");
        }

        var fromClause = hasSearch
            ? "FROM items_fts f INNER JOIN items i ON i.id = f.item_id INNER JOIN statuses s ON s.id = i.status_id"
            : "FROM items i INNER JOIN statuses s ON s.id = i.status_id";

        if (hasSearch)
        {
            whereClauses.Add("items_fts MATCH @fts");
            parameters.Add(("@fts", ftsQuery));
        }

        var whereSql = whereClauses.Count > 0 ? "WHERE " + string.Join(" AND ", whereClauses) : string.Empty;

        // Cursor offset for deterministic pagination
        var offset = 0;
        if (!string.IsNullOrWhiteSpace(filter.Cursor) && int.TryParse(filter.Cursor, out var parsedOffset) && parsedOffset >= 0)
        {
            offset = parsedOffset;
        }

        // Total count
        int totalCount;
        await using (var countCmd = conn.CreateCommand())
        {
            countCmd.CommandText = $"SELECT COUNT(*) {fromClause} {whereSql};";
            foreach (var (name, value) in parameters)
                countCmd.Parameters.AddWithValue(name, value);
            totalCount = Convert.ToInt32(await countCmd.ExecuteScalarAsync(ct));
        }

        // Select rows
        var snippetExpr = hasSearch
            ? """
              COALESCE(
                  NULLIF(snippet(items_fts, 3, '<mark>', '</mark>', '…', 18), ''),
                  NULLIF(snippet(items_fts, 4, '<mark>', '</mark>', '…', 18), ''),
                  NULLIF(snippet(items_fts, 1, '<mark>', '</mark>', '…', 18), '')
              ) AS hit_snippet
              """
            : "NULL AS hit_snippet";

        // bm25 weights: item_id (0), title (10), sender (5), body (1), attachments_text (0.5)
        var orderBy = hasSearch
            ? "ORDER BY bm25(items_fts, 0.0, 10.0, 5.0, 1.0, 0.5) ASC, i.created_at DESC"
            : "ORDER BY s.is_closed ASC, CASE WHEN i.due_on IS NULL THEN 1 ELSE 0 END ASC, i.due_on ASC, i.priority ASC, i.created_at DESC";

        var rows = new List<(ItemRow Row, string? Snippet)>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT
                    i.id, i.parent_id, i.title, i.body, i.source_type, i.source_app,
                    i.sender_name, i.sender_email, i.received_at,
                    i.status_id, s.name, s.color, s.is_closed,
                    i.priority, i.due_on, i.due_time, i.ai_access, i.ai_access_why, i.ai_summary,
                    i.created_at, i.updated_at,
                    (SELECT COUNT(*) FROM attachments a WHERE a.item_id = i.id AND a.is_deleted = 0) AS att_count,
                    (SELECT COUNT(*) FROM items sub WHERE sub.parent_id = i.id AND sub.is_deleted = 0) AS sub_count,
                    (SELECT COUNT(*) FROM items sub INNER JOIN statuses ss ON ss.id = sub.status_id WHERE sub.parent_id = i.id AND sub.is_deleted = 0 AND ss.is_closed = 1) AS sub_done,
                    EXISTS (SELECT 1 FROM ai_proposals p WHERE p.item_id = i.id AND p.is_deleted = 0 AND p.state = 'pending') AS has_prop,
                    {snippetExpr}
                {fromClause}
                {whereSql}
                {orderBy}
                LIMIT @limit OFFSET @offset;
                """;

            foreach (var (name, value) in parameters)
                cmd.Parameters.AddWithValue(name, value);
            cmd.Parameters.AddWithValue("@limit", limit + 1);
            cmd.Parameters.AddWithValue("@offset", offset);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var row = new ItemRow(
                    Id: reader.GetString(0),
                    ParentId: reader.IsDBNull(1) ? null : reader.GetString(1),
                    Title: reader.GetString(2),
                    Body: reader.GetString(3),
                    SourceType: reader.GetString(4),
                    SourceApp: reader.IsDBNull(5) ? null : reader.GetString(5),
                    SenderName: reader.IsDBNull(6) ? null : reader.GetString(6),
                    SenderEmail: reader.IsDBNull(7) ? null : reader.GetString(7),
                    ReceivedAt: reader.IsDBNull(8) ? null : reader.GetString(8),
                    StatusId: reader.GetString(9),
                    StatusName: reader.GetString(10),
                    StatusColor: reader.GetString(11),
                    IsClosed: reader.GetInt32(12) != 0,
                    Priority: reader.GetInt32(13),
                    DueOn: reader.IsDBNull(14) ? null : reader.GetString(14),
                    DueTime: reader.IsDBNull(15) ? null : reader.GetString(15),
                    AiAccess: reader.GetString(16),
                    AiAccessWhy: reader.IsDBNull(17) ? null : reader.GetString(17),
                    AiSummary: reader.IsDBNull(18) ? null : reader.GetString(18),
                    CreatedAt: reader.GetString(19),
                    UpdatedAt: reader.GetString(20),
                    AttachmentCount: reader.GetInt32(21),
                    SubtaskCount: reader.GetInt32(22),
                    CompletedSubtaskCount: reader.GetInt32(23),
                    HasPendingProposal: reader.GetInt32(24) != 0);

                var snippet = reader.IsDBNull(25) ? null : reader.GetString(25);
                rows.Add((row, snippet));
            }
        }

        string? nextCursor = null;
        if (rows.Count > limit)
        {
            rows.RemoveAt(rows.Count - 1);
            nextCursor = (offset + limit).ToString();
        }

        // Batch-load categories for the returned items
        var itemIds = rows.Select(r => r.Row.Id).ToList();
        var catMap = new Dictionary<string, List<CategoryDto>>(StringComparer.Ordinal);
        if (itemIds.Count > 0)
        {
            var catPairs = await (
                from ic in _db.ItemCategories.AsNoTracking()
                join c in _db.Categories.AsNoTracking() on ic.CategoryId equals c.Id
                where itemIds.Contains(ic.ItemId) && !ic.IsDeleted && !c.IsDeleted
                orderby c.SortOrder, c.Name
                select new { ic.ItemId, Category = new CategoryDto(c.Id, c.Name, c.Color, c.AllowAi, c.ParentId, c.SortOrder) }
            ).ToListAsync(ct);

            foreach (var pair in catPairs)
            {
                if (!catMap.TryGetValue(pair.ItemId, out var list))
                {
                    list = [];
                    catMap[pair.ItemId] = list;
                }
                list.Add(pair.Category);
            }
        }

        var entries = rows.Select(x =>
        {
            var r = x.Row;
            var preview = string.IsNullOrWhiteSpace(r.Body)
                ? null
                : (r.Body.Length <= 180 ? r.Body : r.Body[..180].TrimEnd() + "…");

            return new ItemListEntryDto(
                Id: r.Id,
                ParentId: r.ParentId,
                Title: r.Title,
                BodyPreview: preview,
                Snippet: x.Snippet,
                SourceType: r.SourceType,
                SourceApp: r.SourceApp,
                SenderName: r.SenderName,
                SenderEmail: r.SenderEmail,
                ReceivedAt: r.ReceivedAt,
                StatusId: r.StatusId,
                StatusName: r.StatusName,
                StatusColor: r.StatusColor,
                IsClosed: r.IsClosed,
                Priority: r.Priority,
                DueOn: r.DueOn,
                DueTime: r.DueTime,
                AiAccess: r.AiAccess,
                AiAccessWhy: r.AiAccessWhy,
                AiSummary: r.AiSummary,
                AttachmentCount: r.AttachmentCount,
                SubtaskCount: r.SubtaskCount,
                CompletedSubtaskCount: r.CompletedSubtaskCount,
                HasPendingProposal: r.HasPendingProposal,
                Categories: catMap.GetValueOrDefault(r.Id) ?? [],
                CreatedAt: r.CreatedAt,
                UpdatedAt: r.UpdatedAt);
        }).ToList();

        return new PagedResult<ItemListEntryDto>(entries, nextCursor, totalCount);
    }

    public async Task UpsertFtsRowAsync(string itemId, CancellationToken ct)
    {
        var item = await _db.Items.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, ct);
        await DeleteFtsRowAsync(itemId, ct);

        if (item == null || item.IsDeleted)
            return;

        var attTexts = await _db.Attachments.AsNoTracking()
            .Where(a => a.ItemId == itemId && !a.IsDeleted && a.ExtractedText != "")
            .Select(a => a.FileName + " " + a.ExtractedText)
            .ToListAsync(ct);

        var senderText = $"{item.SenderName ?? ""} {item.SenderEmail ?? ""}".Trim();
        var attachmentsCombined = string.Join("\n", attTexts);

        await _db.Database.ExecuteSqlRawAsync(
            "INSERT INTO items_fts (item_id, title, sender, body, attachments_text) VALUES ({0}, {1}, {2}, {3}, {4});",
            [
                item.Id,
                TextFolding.Fold(item.Title),
                TextFolding.Fold(senderText),
                TextFolding.Fold(item.Body),
                TextFolding.Fold(attachmentsCombined)
            ],
            ct);
    }

    public async Task DeleteFtsRowAsync(string itemId, CancellationToken ct)
    {
        await _db.Database.ExecuteSqlRawAsync(
            "DELETE FROM items_fts WHERE item_id = {0};",
            [itemId],
            ct);
    }

    private async Task UpsertBlobStateAsync(string sha256, long sizeBytes, string now, CancellationToken ct)
    {
        var existing = await _db.BlobStates.FirstOrDefaultAsync(b => b.Sha256 == sha256, ct);
        if (existing == null)
        {
            _db.BlobStates.Add(new BlobStateEntity
            {
                Sha256 = sha256,
                Present = true,
                SizeBytes = sizeBytes,
                UpdatedAt = now
            });
        }
        else
        {
            existing.Present = true;
            existing.SizeBytes = sizeBytes;
            existing.UpdatedAt = now;
        }
    }

    private async Task EnqueueOcrAsync(string attId, string itemId, string sha256, string mimeType, string now, CancellationToken ct)
    {
        var existing = await _db.OcrQueue.FirstOrDefaultAsync(q => q.AttachmentId == attId, ct);
        if (existing == null)
        {
            _db.OcrQueue.Add(new OcrQueueEntity
            {
                AttachmentId = attId,
                ItemId = itemId,
                Sha256 = sha256,
                MimeType = mimeType,
                State = "pending",
                Attempts = 0,
                EnqueuedAt = now,
                UpdatedAt = now
            });
        }
    }

    private sealed record ItemRow(
        string Id, string? ParentId, string Title, string Body, string SourceType, string? SourceApp,
        string? SenderName, string? SenderEmail, string? ReceivedAt,
        string StatusId, string StatusName, string StatusColor, bool IsClosed,
        int Priority, string? DueOn, string? DueTime, string AiAccess, string? AiAccessWhy, string? AiSummary,
        string CreatedAt, string UpdatedAt,
        int AttachmentCount, int SubtaskCount, int CompletedSubtaskCount, bool HasPendingProposal);
}
