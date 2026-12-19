namespace Sidro.Data.Models;

public sealed record CategoryDto(
    string Id,
    string Name,
    string Color,
    bool AllowAi,
    string? ParentId,
    int SortOrder);

public sealed record StatusDto(
    string Id,
    string Name,
    string Color,
    bool IsDefault,
    bool IsClosed,
    int SortOrder);

public sealed record AttachmentDto(
    string Id,
    string ItemId,
    string FileName,
    string MimeType,
    long SizeBytes,
    string Sha256,
    string TextState,
    bool HasExtractedText,
    string CreatedAt);

public sealed record SubtaskDto(
    string Id,
    string Title,
    string StatusId,
    bool IsClosed,
    string? DueOn,
    string? DueTime,
    int Priority);

public sealed record AiProposalDto(
    string Id,
    string ItemId,
    string Origin,
    string? Summary,
    string CategoriesJson,
    int? Priority,
    string? DueOn,
    string SubtasksJson,
    string State,
    string? DecidedAt,
    string CreatedAt);

public sealed record ItemListEntryDto(
    string Id,
    string? ParentId,
    string Title,
    string? BodyPreview,
    string? Snippet,
    string SourceType,
    string? SourceApp,
    string? SenderName,
    string? SenderEmail,
    string? ReceivedAt,
    string StatusId,
    string StatusName,
    string StatusColor,
    bool IsClosed,
    int Priority,
    string? DueOn,
    string? DueTime,
    string AiAccess,
    string? AiAccessWhy,
    string? AiSummary,
    int AttachmentCount,
    int SubtaskCount,
    int CompletedSubtaskCount,
    bool HasPendingProposal,
    IReadOnlyList<CategoryDto> Categories,
    string CreatedAt,
    string UpdatedAt);

public sealed record ItemDetailDto(
    string Id,
    string? ParentId,
    string Title,
    string Body,
    string SourceType,
    string? SourceApp,
    string? SourceRef,
    string? SourceUrl,
    string? SenderName,
    string? SenderEmail,
    string? ReceivedAt,
    string StatusId,
    string StatusName,
    string StatusColor,
    bool IsClosed,
    int Priority,
    string? DueOn,
    string? DueTime,
    string AiAccess,
    string? AiAccessWhy,
    string? AiSummary,
    IReadOnlyList<CategoryDto> Categories,
    IReadOnlyList<AttachmentDto> Attachments,
    IReadOnlyList<SubtaskDto> Subtasks,
    AiProposalDto? PendingProposal,
    string CreatedAt,
    string UpdatedAt,
    bool IsDeleted);

public sealed record ItemQueryFilter(
    string? Query = null,
    string? StatusId = null,
    string? CategoryId = null,
    string? SourceType = null,
    string? Due = null, // today | overdue | week | none
    bool? HasAttachment = null,
    bool? HasPendingProposal = null,
    bool IncludeClosed = false,
    bool IncludeDeleted = false,
    bool IncludeSubtasks = false,
    string? Cursor = null,
    int Limit = 50);

public sealed record PagedResult<T>(
    IReadOnlyList<T> Items,
    string? NextCursor,
    int TotalCount);

public sealed record CreateItemInput(
    string? RawLine,
    string? Title,
    string? Body,
    string? ParentId,
    string? StatusId,
    int? Priority,
    string? DueOn,
    string? DueTime,
    IReadOnlyList<string>? CategoryIds,
    bool IsPrivate,
    string? SourceType = null,
    string? SourceApp = null);

public sealed record UpdateItemInput(
    string? Title = null,
    string? Body = null,
    string? StatusId = null,
    int? Priority = null,
    string? DueOn = null,
    bool ClearDueOn = false,
    string? DueTime = null,
    bool ClearDueTime = false,
    string? AiAccess = null,
    IReadOnlyList<string>? CategoryIds = null);

public sealed record IngestAttachmentInput(
    string FileName,
    string MimeType,
    long SizeBytes,
    string Sha256,
    bool NeedsTextExtraction);

public sealed record IngestItemInput(
    string Id,
    string SourceRef,
    string SourceType,
    string SourceApp,
    string Title,
    string Body,
    string? SourceUrl,
    string? SenderName,
    string? SenderEmail,
    string? ReceivedAt,
    bool IsPrivate,
    IReadOnlyList<IngestAttachmentInput> Attachments);

public sealed record IngestResult(
    ItemDetailDto Item,
    bool Duplicate,
    bool Restored,
    int AttachmentsAdded);
