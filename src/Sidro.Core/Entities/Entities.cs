namespace Sidro.Core.Entities;

public abstract class SyncEntity
{
    public string UpdatedAt { get; set; } = SidroTime.UtcNow();
    public string UpdatedBy { get; set; } = string.Empty;
    public bool IsDeleted { get; set; }
    public long? ServerSeq { get; set; }
    public bool Dirty { get; set; } = true;
}

public sealed class StatusEntity : SyncEntity
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Color { get; set; } = "#4A5568";
    public bool IsDefault { get; set; }
    public bool IsClosed { get; set; }
    public int SortOrder { get; set; }
}

public sealed class CategoryEntity : SyncEntity
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Color { get; set; } = "#0D9488";
    public bool AllowAi { get; set; } = true;
    public string? ParentId { get; set; }
    public int SortOrder { get; set; }
}

public sealed class ItemEntity : SyncEntity
{
    public string Id { get; set; } = string.Empty;
    public string? ParentId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public string SourceType { get; set; } = SourceTypes.Manual;
    public string? SourceApp { get; set; }
    public string? SourceRef { get; set; }
    public string? SourceUrl { get; set; }
    public string? SenderName { get; set; }
    public string? SenderEmail { get; set; }
    public string? ReceivedAt { get; set; }
    public string StatusId { get; set; } = string.Empty;
    public int Priority { get; set; } = 2; // 1 visok, 2 normalan, 3 nizak
    public string? DueOn { get; set; }     // YYYY-MM-DD (local date)
    public string? DueTime { get; set; }   // HH:mm (optional local time)
    public string AiAccess { get; set; } = AiAccessValues.Allow;
    public string? AiAccessWhy { get; set; }
    public string? AiSummary { get; set; }
    public string CreatedAt { get; set; } = SidroTime.UtcNow();

    public List<ItemCategoryEntity> ItemCategories { get; set; } = [];
    public List<AttachmentEntity> Attachments { get; set; } = [];
}

public sealed class ItemCategoryEntity : SyncEntity
{
    public string ItemId { get; set; } = string.Empty;
    public string CategoryId { get; set; } = string.Empty;
}

public sealed class AttachmentEntity : SyncEntity
{
    public string Id { get; set; } = string.Empty;
    public string ItemId { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string MimeType { get; set; } = "application/octet-stream";
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public string TextState { get; set; } = AttachmentTextStates.None;
    public string ExtractedText { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = SidroTime.UtcNow();
}

public sealed class AiProposalEntity : SyncEntity
{
    public string Id { get; set; } = string.Empty;
    public string ItemId { get; set; } = string.Empty;
    public string Origin { get; set; } = string.Empty;
    public string? Summary { get; set; }
    public string CategoriesJson { get; set; } = "[]";
    public int? Priority { get; set; }
    public string? DueOn { get; set; }
    public string SubtasksJson { get; set; } = "[]";
    public string State { get; set; } = ProposalStates.Pending;
    public string? DecidedAt { get; set; }
    public string CreatedAt { get; set; } = SidroTime.UtcNow();
}

public sealed class PrivacyRuleEntity : SyncEntity
{
    public string Id { get; set; } = string.Empty;
    public string MatchType { get; set; } = PrivacyMatchTypes.SenderEmail;
    public string Pattern { get; set; } = string.Empty;
    public string AiAccess { get; set; } = AiAccessValues.Deny;
}

// Non-synced local tables
public sealed class SyncStateEntity
{
    public string Id { get; set; } = "local";
    public string DeviceId { get; set; } = string.Empty;
    public string? ServerUrl { get; set; }
    public long LastPullSeq { get; set; }
    public int SchemaVersion { get; set; } = 1;
}

public sealed class BlobStateEntity
{
    public string Sha256 { get; set; } = string.Empty;
    public bool Present { get; set; }
    public long SizeBytes { get; set; }
    public string UpdatedAt { get; set; } = SidroTime.UtcNow();
}

public sealed class OcrQueueEntity
{
    public string AttachmentId { get; set; } = string.Empty;
    public string ItemId { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public string MimeType { get; set; } = string.Empty;
    public string State { get; set; } = "pending"; // pending | processing | done | failed
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public string EnqueuedAt { get; set; } = SidroTime.UtcNow();
    public string? UpdatedAt { get; set; }
}

public sealed class AuditLogEntity
{
    public long Id { get; set; }
    public string Timestamp { get; set; } = SidroTime.UtcNow();
    public string EventType { get; set; } = string.Empty;
    public string Actor { get; set; } = string.Empty;
    public string? TargetId { get; set; }
    public string? Detail { get; set; }
}

public sealed class SettingEntity
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = SidroTime.UtcNow();
}

public sealed class FailedIngestEntity
{
    public string Id { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string SourceApp { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string? StoredPath { get; set; }
    public bool IsPrivate { get; set; }
    public string CreatedAt { get; set; } = SidroTime.UtcNow();
    public bool Resolved { get; set; }
}

public sealed class AiConnectionEntity
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string TokenHash { get; set; } = string.Empty;
    public string Scopes { get; set; } = "read,capture,propose";
    public string CreatedAt { get; set; } = SidroTime.UtcNow();
    public string ExpiresAt { get; set; } = string.Empty;
    public string? LastUsedAt { get; set; }
    public string? RevokedAt { get; set; }
}

public sealed class DeviceEntity
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Platform { get; set; } = "desktop"; // desktop | android | web
    public string TokenHash { get; set; } = string.Empty;
    public long LastPullSeq { get; set; }
    public string CreatedAt { get; set; } = SidroTime.UtcNow();
    public string? LastSeenAt { get; set; }
    public string? RevokedAt { get; set; }
}

public sealed class SyncSeqEntity
{
    public int Id { get; set; } = 1;
    public long NextSeq { get; set; } = 1;
}

public sealed class ConflictLogEntity
{
    public string Id { get; set; } = string.Empty;
    public string TableName { get; set; } = string.Empty;
    public string RowId { get; set; } = string.Empty;
    public string WinnerJson { get; set; } = string.Empty;
    public string LoserJson { get; set; } = string.Empty;
    public string WinnerDevice { get; set; } = string.Empty;
    public string LoserDevice { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = SidroTime.UtcNow();
    public string? RestoredAt { get; set; }
}

public static class SourceTypes
{
    public const string Manual = "manual";
    public const string Email = "email";
    public const string Pdf = "pdf";
    public const string Ai = "ai";
}

public static class SourceApps
{
    public const string Outlook = "outlook";
    public const string Gmail = "gmail";
    public const string Thunderbird = "thunderbird";
    public const string File = "file";
    public const string Ext = "ext";
    public const string Tray = "tray";
    public const string Web = "web";
    public const string WatchedFolder = "folder";
}

public static class AiAccessValues
{
    public const string Allow = "allow";
    public const string Deny = "deny";
}

public static class AttachmentTextStates
{
    public const string None = "none";
    public const string Pending = "pending";
    public const string Text = "text";
    public const string Ocr = "ocr";
    public const string Failed = "failed";
}

public static class ProposalStates
{
    public const string Pending = "pending";
    public const string Accepted = "accepted";
    public const string Partial = "partial";
    public const string Rejected = "rejected";
}

public static class PrivacyMatchTypes
{
    public const string SenderEmail = "sender_email";
    public const string SenderDomain = "sender_domain";
    public const string SubjectContains = "subject_contains";
}
