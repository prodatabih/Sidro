using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Sidro.Core;
using Sidro.Core.Entities;
using Sidro.Data;

namespace Sidro.Mcp;

/// <summary>
/// Manages AI proposals (ai_proposals).
/// Creating a proposal NEVER modifies items; only user confirmation via DecideAsync applies chosen fields & subtasks (AC-14).
/// </summary>
public sealed class ProposalService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly SidroDbContext _db;
    private readonly ItemRepository _items;
    private readonly AiVisibilityRepository _visibility;

    public ProposalService(SidroDbContext db, ItemRepository items, AiVisibilityRepository visibility)
    {
        _db = db;
        _items = items;
        _visibility = visibility;
    }

    private async Task<string> GetDeviceIdAsync(CancellationToken ct)
    {
        var state = await _db.SyncStates.AsNoTracking().FirstOrDefaultAsync(x => x.Id == "local", ct);
        return state?.DeviceId ?? "local";
    }

    public async Task<ProposalDetailDto> CreateProposalAsync(
        string itemId,
        string origin,
        ProposeTriageInput input,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(itemId))
            throw new ArgumentException("ID stavke je obavezan.", nameof(itemId));
        if (string.IsNullOrWhiteSpace(input.Summary))
            throw new ArgumentException("Sažetak prijedloga je obavezan.", nameof(input.Summary));

        // Enforce AI visibility rules strictly via ai_items view
        if (!await _visibility.IsItemVisibleAsync(itemId, ct))
            throw new KeyNotFoundException("Stavka nije pronađena ili nije dostupna AI-ju.");

        // Validate category names against existing categories (AI cannot create categories!)
        var activeCategories = await _db.Categories.AsNoTracking()
            .Where(c => !c.IsDeleted)
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.Name)
            .ToListAsync(ct);

        var resolvedCategories = new List<string>();
        if (input.CategoryNames != null)
        {
            foreach (var rawName in input.CategoryNames.Where(n => !string.IsNullOrWhiteSpace(n)))
            {
                var matched = MatchCategoryByName(activeCategories, rawName);
                if (matched == null)
                {
                    var validList = string.Join(", ", activeCategories.Select(c => c.Name));
                    throw new ArgumentException($"Nepoznata kategorija '{rawName}'. Važeće kategorije: {validList}");
                }
                if (!resolvedCategories.Contains(matched.Name, StringComparer.OrdinalIgnoreCase))
                    resolvedCategories.Add(matched.Name);
            }
        }

        int? priority = input.Priority.HasValue ? Math.Clamp(input.Priority.Value, 1, 3) : null;
        string? dueOn = string.IsNullOrWhiteSpace(input.DueOn) ? null : input.DueOn.Trim();

        var sanitizedSubtasks = (input.Subtasks ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s.Title))
            .Select(s => new ProposedSubtaskInput(
                s.Title.Trim(),
                string.IsNullOrWhiteSpace(s.DueOn) ? null : s.DueOn.Trim(),
                s.Priority.HasValue ? Math.Clamp(s.Priority.Value, 1, 3) : null))
            .ToList();

        var now = SidroTime.UtcNow();
        var deviceId = await GetDeviceIdAsync(ct);

        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        // Newer proposal for the same item supersedes any older pending proposal
        var olderPending = await _db.AiProposals
            .Where(p => p.ItemId == itemId && !p.IsDeleted && p.State == ProposalStates.Pending)
            .ToListAsync(ct);

        foreach (var old in olderPending)
        {
            old.State = ProposalStates.Rejected;
            old.DecidedAt = now;
            old.UpdatedAt = now;
            old.UpdatedBy = deviceId;
            old.Dirty = true;
        }

        var proposal = new AiProposalEntity
        {
            Id = SidroIds.NewManualId(),
            ItemId = itemId,
            Origin = string.IsNullOrWhiteSpace(origin) ? "mcp" : origin,
            Summary = input.Summary.Trim(),
            CategoriesJson = JsonSerializer.Serialize(resolvedCategories),
            Priority = priority,
            DueOn = dueOn,
            SubtasksJson = JsonSerializer.Serialize(sanitizedSubtasks),
            State = ProposalStates.Pending,
            DecidedAt = null,
            CreatedAt = now,
            UpdatedAt = now,
            UpdatedBy = deviceId,
            IsDeleted = false,
            Dirty = true
        };

        _db.AiProposals.Add(proposal);
        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return ToDetailDto(proposal, null);
    }

    public async Task<IReadOnlyList<ProposalDetailDto>> ListAsync(string? state = null, CancellationToken ct = default)
    {
        var query =
            from p in _db.AiProposals.AsNoTracking()
            join i in _db.Items.AsNoTracking() on p.ItemId equals i.Id
            where !p.IsDeleted && !i.IsDeleted
            select new { Proposal = p, ItemTitle = i.Title };

        if (!string.IsNullOrWhiteSpace(state))
        {
            var normalized = state.Trim().ToLowerInvariant();
            query = query.Where(x => x.Proposal.State == normalized);
        }

        var rows = await query
            .OrderByDescending(x => x.Proposal.CreatedAt)
            .Take(100)
            .ToListAsync(ct);

        return rows.Select(x => ToDetailDto(x.Proposal, x.ItemTitle)).ToList();
    }

    public async Task<DecideProposalResult?> DecideAsync(
        string proposalId,
        DecideProposalRequest request,
        CancellationToken ct = default)
    {
        var proposal = await _db.AiProposals
            .FirstOrDefaultAsync(p => p.Id == proposalId && !p.IsDeleted, ct);
        if (proposal == null)
            return null;

        if (proposal.State != ProposalStates.Pending)
            throw new InvalidOperationException("O ovom prijedlogu je već odlučeno.");

        var item = await _db.Items.FirstOrDefaultAsync(i => i.Id == proposal.ItemId && !i.IsDeleted, ct);
        if (item == null)
            throw new KeyNotFoundException("Stavka za ovaj prijedlog više ne postoji.");

        var now = SidroTime.UtcNow();
        var deviceId = await GetDeviceIdAsync(ct);

        var proposedCategories = DeserializeStringList(proposal.CategoriesJson);
        var proposedSubtasks = DeserializeSubtasks(proposal.SubtasksJson);

        if (request.RejectAll)
        {
            proposal.State = ProposalStates.Rejected;
            proposal.DecidedAt = now;
            proposal.UpdatedAt = now;
            proposal.UpdatedBy = deviceId;
            proposal.Dirty = true;
            await _db.SaveChangesAsync(ct);
            return new DecideProposalResult(ToDetailDto(proposal, item.Title), 0);
        }

        var totalProposedParts = 0;
        var acceptedParts = 0;

        if (!string.IsNullOrWhiteSpace(proposal.Summary)) totalProposedParts++;
        if (proposal.Priority.HasValue) totalProposedParts++;
        if (!string.IsNullOrWhiteSpace(proposal.DueOn)) totalProposedParts++;
        totalProposedParts += proposedCategories.Count;
        totalProposedParts += proposedSubtasks.Count;

        var defaultStatusId = await _items.GetDefaultStatusIdAsync(ct);
        var activeCategories = await _db.Categories.AsNoTracking()
            .Where(c => !c.IsDeleted)
            .ToListAsync(ct);

        var createdSubtaskIds = new List<string>();
        var itemModified = false;

        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        if (request.ApplySummary && !string.IsNullOrWhiteSpace(proposal.Summary))
        {
            item.AiSummary = proposal.Summary;
            itemModified = true;
            acceptedParts++;
        }

        if (request.ApplyPriority && proposal.Priority.HasValue)
        {
            item.Priority = Math.Clamp(proposal.Priority.Value, 1, 3);
            itemModified = true;
            acceptedParts++;
        }

        if (request.ApplyDueOn && !string.IsNullOrWhiteSpace(proposal.DueOn))
        {
            item.DueOn = proposal.DueOn;
            itemModified = true;
            acceptedParts++;
        }

        // Confirmed categories (null = confirm all proposed; empty list = confirm none)
        var confirmedCats = request.ConfirmedCategoryNames ?? proposedCategories;
        if (confirmedCats.Count > 0)
        {
            var existingLinks = await _db.ItemCategories
                .Where(ic => ic.ItemId == item.Id)
                .ToListAsync(ct);

            foreach (var catName in confirmedCats)
            {
                var cat = MatchCategoryByName(activeCategories, catName);
                if (cat == null) continue;

                var existingLink = existingLinks.FirstOrDefault(l => l.CategoryId == cat.Id);
                if (existingLink != null)
                {
                    if (existingLink.IsDeleted)
                    {
                        existingLink.IsDeleted = false;
                        existingLink.UpdatedAt = now;
                        existingLink.UpdatedBy = deviceId;
                        existingLink.Dirty = true;
                    }
                }
                else
                {
                    _db.ItemCategories.Add(new ItemCategoryEntity
                    {
                        ItemId = item.Id,
                        CategoryId = cat.Id,
                        UpdatedAt = now,
                        UpdatedBy = deviceId,
                        IsDeleted = false,
                        Dirty = true
                    });
                }

                itemModified = true;
                acceptedParts++;
            }
        }

        // Confirmed subtasks (null = confirm all proposed; specific indexes = confirm ONLY those per AC-14!)
        var confirmedIndexes = request.ConfirmedSubtaskIndexes != null
            ? request.ConfirmedSubtaskIndexes.Distinct().Where(idx => idx >= 0 && idx < proposedSubtasks.Count).ToList()
            : Enumerable.Range(0, proposedSubtasks.Count).ToList();

        foreach (var idx in confirmedIndexes)
        {
            var sub = proposedSubtasks[idx];
            var subEntity = new ItemEntity
            {
                Id = SidroIds.NewManualId(),
                ParentId = item.Id,
                Title = sub.Title,
                Body = string.Empty,
                SourceType = SourceTypes.Ai,
                SourceApp = "ai_proposal",
                StatusId = defaultStatusId,
                Priority = sub.Priority ?? item.Priority,
                DueOn = sub.DueOn,
                AiAccess = item.AiAccess,
                AiAccessWhy = "inherited_parent",
                CreatedAt = now,
                UpdatedAt = now,
                UpdatedBy = deviceId,
                IsDeleted = false,
                Dirty = true
            };

            _db.Items.Add(subEntity);
            createdSubtaskIds.Add(subEntity.Id);
            acceptedParts++;
        }

        if (itemModified)
        {
            item.UpdatedAt = now;
            item.UpdatedBy = deviceId;
            item.Dirty = true;
        }

        proposal.State = acceptedParts == 0
            ? ProposalStates.Rejected
            : (acceptedParts >= totalProposedParts ? ProposalStates.Accepted : ProposalStates.Partial);
        proposal.DecidedAt = now;
        proposal.UpdatedAt = now;
        proposal.UpdatedBy = deviceId;
        proposal.Dirty = true;

        await _db.SaveChangesAsync(ct);

        if (itemModified)
        {
            await _items.UpsertFtsRowAsync(item.Id, ct);
        }

        foreach (var subId in createdSubtaskIds)
        {
            await _items.UpsertFtsRowAsync(subId, ct);
        }

        await tx.CommitAsync(ct);

        return new DecideProposalResult(ToDetailDto(proposal, item.Title), createdSubtaskIds.Count);
    }

    public static CategoryEntity? MatchCategoryByName(IReadOnlyList<CategoryEntity> categories, string name)
    {
        var folded = TextFolding.FoldFull(name);
        return categories.FirstOrDefault(c =>
            string.Equals(c.Name, name.Trim(), StringComparison.OrdinalIgnoreCase) ||
            TextFolding.FoldFull(c.Name) == folded);
    }

    public static ProposalDetailDto ToDetailDto(AiProposalEntity p, string? itemTitle) =>
        new(
            Id: p.Id,
            ItemId: p.ItemId,
            ItemTitle: itemTitle,
            Origin: p.Origin,
            Summary: p.Summary,
            CategoryNames: DeserializeStringList(p.CategoriesJson),
            Priority: p.Priority,
            DueOn: p.DueOn,
            Subtasks: DeserializeSubtasks(p.SubtasksJson),
            State: p.State,
            DecidedAt: p.DecidedAt,
            CreatedAt: p.CreatedAt);

    private static IReadOnlyList<string> DeserializeStringList(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json, JsonOpts) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static IReadOnlyList<ProposedSubtaskInput> DeserializeSubtasks(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<ProposedSubtaskInput>>(json, JsonOpts) ?? [];
        }
        catch
        {
            return [];
        }
    }
}
