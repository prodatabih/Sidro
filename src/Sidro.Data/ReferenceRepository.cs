using Microsoft.EntityFrameworkCore;
using Sidro.Core;
using Sidro.Core.Entities;
using Sidro.Data.Models;

namespace Sidro.Data;

public sealed class ReferenceRepository
{
    private readonly SidroDbContext _db;

    public ReferenceRepository(SidroDbContext db)
    {
        _db = db;
    }

    private async Task<string> GetDeviceIdAsync(CancellationToken ct)
    {
        var state = await _db.SyncStates.AsNoTracking().FirstOrDefaultAsync(x => x.Id == "local", ct);
        return state?.DeviceId ?? "local";
    }

    // --- Categories ---
    public async Task<IReadOnlyList<CategoryDto>> GetCategoriesAsync(CancellationToken ct = default) =>
        await _db.Categories.AsNoTracking()
            .Where(c => !c.IsDeleted)
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.Name)
            .Select(c => new CategoryDto(c.Id, c.Name, c.Color, c.AllowAi, c.ParentId, c.SortOrder))
            .ToListAsync(ct);

    public async Task<CategoryDto> CreateCategoryAsync(string name, string color, bool allowAi, string? parentId, int sortOrder, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Naziv kategorije je obavezan.");

        var now = SidroTime.UtcNow();
        var deviceId = await GetDeviceIdAsync(ct);

        var entity = new CategoryEntity
        {
            Id = SidroIds.NewManualId(),
            Name = name.Trim(),
            Color = string.IsNullOrWhiteSpace(color) ? "#0D9488" : color.Trim(),
            AllowAi = allowAi,
            ParentId = string.IsNullOrWhiteSpace(parentId) ? null : parentId,
            SortOrder = sortOrder,
            UpdatedAt = now,
            UpdatedBy = deviceId,
            IsDeleted = false,
            Dirty = true
        };

        _db.Categories.Add(entity);
        await _db.SaveChangesAsync(ct);
        return new CategoryDto(entity.Id, entity.Name, entity.Color, entity.AllowAi, entity.ParentId, entity.SortOrder);
    }

    public async Task<CategoryDto?> UpdateCategoryAsync(string id, string? name, string? color, bool? allowAi, string? parentId, int? sortOrder, CancellationToken ct = default)
    {
        var entity = await _db.Categories.FirstOrDefaultAsync(c => c.Id == id && !c.IsDeleted, ct);
        if (entity == null) return null;

        if (!string.IsNullOrWhiteSpace(name)) entity.Name = name.Trim();
        if (!string.IsNullOrWhiteSpace(color)) entity.Color = color.Trim();
        if (allowAi.HasValue) entity.AllowAi = allowAi.Value;
        if (parentId != null) entity.ParentId = string.IsNullOrWhiteSpace(parentId) ? null : parentId;
        if (sortOrder.HasValue) entity.SortOrder = sortOrder.Value;

        entity.UpdatedAt = SidroTime.UtcNow();
        entity.UpdatedBy = await GetDeviceIdAsync(ct);
        entity.Dirty = true;

        await _db.SaveChangesAsync(ct);
        return new CategoryDto(entity.Id, entity.Name, entity.Color, entity.AllowAi, entity.ParentId, entity.SortOrder);
    }

    public async Task<bool> DeleteCategoryAsync(string id, CancellationToken ct = default)
    {
        var entity = await _db.Categories.FirstOrDefaultAsync(c => c.Id == id && !c.IsDeleted, ct);
        if (entity == null) return false;

        var now = SidroTime.UtcNow();
        var deviceId = await GetDeviceIdAsync(ct);

        entity.IsDeleted = true;
        entity.UpdatedAt = now;
        entity.UpdatedBy = deviceId;
        entity.Dirty = true;

        var links = await _db.ItemCategories.Where(ic => ic.CategoryId == id && !ic.IsDeleted).ToListAsync(ct);
        foreach (var link in links)
        {
            link.IsDeleted = true;
            link.UpdatedAt = now;
            link.UpdatedBy = deviceId;
            link.Dirty = true;
        }

        await _db.SaveChangesAsync(ct);
        return true;
    }

    // --- Statuses ---
    public async Task<IReadOnlyList<StatusDto>> GetStatusesAsync(CancellationToken ct = default) =>
        await _db.Statuses.AsNoTracking()
            .Where(s => !s.IsDeleted)
            .OrderBy(s => s.SortOrder)
            .ThenBy(s => s.Name)
            .Select(s => new StatusDto(s.Id, s.Name, s.Color, s.IsDefault, s.IsClosed, s.SortOrder))
            .ToListAsync(ct);

    public async Task<StatusDto> CreateStatusAsync(string name, string color, bool isDefault, bool isClosed, int sortOrder, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Naziv statusa je obavezan.");

        var now = SidroTime.UtcNow();
        var deviceId = await GetDeviceIdAsync(ct);

        if (isDefault)
        {
            var others = await _db.Statuses.Where(s => s.IsDefault && !s.IsDeleted).ToListAsync(ct);
            foreach (var o in others)
            {
                o.IsDefault = false;
                o.UpdatedAt = now;
                o.UpdatedBy = deviceId;
                o.Dirty = true;
            }
        }

        var entity = new StatusEntity
        {
            Id = SidroIds.NewManualId(),
            Name = name.Trim(),
            Color = string.IsNullOrWhiteSpace(color) ? "#4A5568" : color.Trim(),
            IsDefault = isDefault,
            IsClosed = isClosed,
            SortOrder = sortOrder,
            UpdatedAt = now,
            UpdatedBy = deviceId,
            IsDeleted = false,
            Dirty = true
        };

        _db.Statuses.Add(entity);
        await _db.SaveChangesAsync(ct);
        return new StatusDto(entity.Id, entity.Name, entity.Color, entity.IsDefault, entity.IsClosed, entity.SortOrder);
    }

    public async Task<StatusDto?> UpdateStatusAsync(string id, string? name, string? color, bool? isDefault, bool? isClosed, int? sortOrder, CancellationToken ct = default)
    {
        var entity = await _db.Statuses.FirstOrDefaultAsync(s => s.Id == id && !s.IsDeleted, ct);
        if (entity == null) return null;

        var now = SidroTime.UtcNow();
        var deviceId = await GetDeviceIdAsync(ct);

        if (isDefault == true && !entity.IsDefault)
        {
            var others = await _db.Statuses.Where(s => s.IsDefault && s.Id != id && !s.IsDeleted).ToListAsync(ct);
            foreach (var o in others)
            {
                o.IsDefault = false;
                o.UpdatedAt = now;
                o.UpdatedBy = deviceId;
                o.Dirty = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(name)) entity.Name = name.Trim();
        if (!string.IsNullOrWhiteSpace(color)) entity.Color = color.Trim();
        if (isDefault.HasValue) entity.IsDefault = isDefault.Value;
        if (isClosed.HasValue) entity.IsClosed = isClosed.Value;
        if (sortOrder.HasValue) entity.SortOrder = sortOrder.Value;

        entity.UpdatedAt = now;
        entity.UpdatedBy = deviceId;
        entity.Dirty = true;

        await _db.SaveChangesAsync(ct);
        return new StatusDto(entity.Id, entity.Name, entity.Color, entity.IsDefault, entity.IsClosed, entity.SortOrder);
    }

    public async Task<bool> DeleteStatusAsync(string id, CancellationToken ct = default)
    {
        var entity = await _db.Statuses.FirstOrDefaultAsync(s => s.Id == id && !s.IsDeleted, ct);
        if (entity == null || entity.IsDefault) return false;

        var inUse = await _db.Items.AnyAsync(i => i.StatusId == id && !i.IsDeleted, ct);
        if (inUse)
            throw new InvalidOperationException("Status se koristi na postojećim stavkama i ne može se obrisati.");

        entity.IsDeleted = true;
        entity.UpdatedAt = SidroTime.UtcNow();
        entity.UpdatedBy = await GetDeviceIdAsync(ct);
        entity.Dirty = true;

        await _db.SaveChangesAsync(ct);
        return true;
    }

    // --- Privacy Rules ---
    public async Task<IReadOnlyList<PrivacyRuleEntity>> GetPrivacyRulesAsync(CancellationToken ct = default) =>
        await _db.PrivacyRules.AsNoTracking()
            .Where(r => !r.IsDeleted)
            .OrderBy(r => r.Id)
            .ToListAsync(ct);

    public async Task<PrivacyRuleEntity> CreatePrivacyRuleAsync(string matchType, string pattern, string aiAccess, CancellationToken ct = default)
    {
        if (matchType is not (PrivacyMatchTypes.SenderEmail or PrivacyMatchTypes.SenderDomain or PrivacyMatchTypes.SubjectContains))
            throw new ArgumentException("Nepoznat tip pravila privatnosti.");
        if (string.IsNullOrWhiteSpace(pattern))
            throw new ArgumentException("Uzorak pravila ne može biti prazan.");
        if (aiAccess is not (AiAccessValues.Allow or AiAccessValues.Deny))
            throw new ArgumentException("ai_access mora biti allow ili deny.");

        var entity = new PrivacyRuleEntity
        {
            Id = SidroIds.NewManualId(),
            MatchType = matchType,
            Pattern = pattern.Trim(),
            AiAccess = aiAccess,
            UpdatedAt = SidroTime.UtcNow(),
            UpdatedBy = await GetDeviceIdAsync(ct),
            IsDeleted = false,
            Dirty = true
        };

        _db.PrivacyRules.Add(entity);
        await _db.SaveChangesAsync(ct);
        return entity;
    }

    public async Task<bool> DeletePrivacyRuleAsync(string id, CancellationToken ct = default)
    {
        var entity = await _db.PrivacyRules.FirstOrDefaultAsync(r => r.Id == id && !r.IsDeleted, ct);
        if (entity == null) return false;

        entity.IsDeleted = true;
        entity.UpdatedAt = SidroTime.UtcNow();
        entity.UpdatedBy = await GetDeviceIdAsync(ct);
        entity.Dirty = true;
        await _db.SaveChangesAsync(ct);
        return true;
    }

    // --- Settings ---
    public async Task<Dictionary<string, string>> GetSettingsAsync(CancellationToken ct = default) =>
        await _db.Settings.AsNoTracking().ToDictionaryAsync(s => s.Key, s => s.Value, ct);

    public async Task SetSettingAsync(string key, string value, CancellationToken ct = default)
    {
        var now = SidroTime.UtcNow();
        var existing = await _db.Settings.FirstOrDefaultAsync(s => s.Key == key, ct);
        if (existing == null)
        {
            _db.Settings.Add(new SettingEntity { Key = key, Value = value, UpdatedAt = now });
        }
        else
        {
            existing.Value = value;
            existing.UpdatedAt = now;
        }
        await _db.SaveChangesAsync(ct);
    }

    // --- Failed Ingests ---
    public async Task<IReadOnlyList<FailedIngestEntity>> GetFailedIngestsAsync(CancellationToken ct = default) =>
        await _db.FailedIngests.AsNoTracking()
            .Where(f => !f.Resolved)
            .OrderByDescending(f => f.CreatedAt)
            .ToListAsync(ct);

    public async Task<FailedIngestEntity> RecordFailedIngestAsync(
        string fileName, string sourceApp, string reason, string? storedPath, bool isPrivate, CancellationToken ct = default)
    {
        var entity = new FailedIngestEntity
        {
            Id = SidroIds.NewManualId(),
            FileName = fileName,
            SourceApp = sourceApp,
            Reason = reason,
            StoredPath = storedPath,
            IsPrivate = isPrivate,
            CreatedAt = SidroTime.UtcNow(),
            Resolved = false
        };
        _db.FailedIngests.Add(entity);
        await _db.SaveChangesAsync(ct);
        return entity;
    }

    public async Task MarkFailedIngestResolvedAsync(string id, CancellationToken ct = default)
    {
        var entity = await _db.FailedIngests.FirstOrDefaultAsync(f => f.Id == id, ct);
        if (entity != null)
        {
            entity.Resolved = true;
            await _db.SaveChangesAsync(ct);
        }
    }

    // --- Audit log (never stores item text, secrets, or tokens) ---
    public async Task WriteAuditAsync(string eventType, string actor, string? targetId = null, string? detail = null, CancellationToken ct = default)
    {
        _db.AuditLogs.Add(new AuditLogEntity
        {
            Timestamp = SidroTime.UtcNow(),
            EventType = eventType,
            Actor = actor,
            TargetId = targetId,
            Detail = detail
        });
        await _db.SaveChangesAsync(ct);
    }
}
