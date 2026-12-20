using System.Text.Json.Serialization;

namespace Sidro.Mcp;

public static class McpScopes
{
    public const string Read = "read";
    public const string Capture = "capture";
    public const string Propose = "propose";
    public const string Write = "write";
}

public static class McpContextKeys
{
    public const string Connection = "SidroMcpConnection";
}

public sealed record AiConnectionContext(
    string ConnectionId,
    string Name,
    IReadOnlySet<string> Scopes)
{
    public bool HasScope(string scope) => Scopes.Contains(scope);
}

public sealed record McpAuthResult(
    AiConnectionContext? Connection,
    bool IsRateLimited,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record AiConnectionDto(
    string Id,
    string Name,
    IReadOnlyList<string> Scopes,
    bool AllowWrite,
    string CreatedAt,
    string ExpiresAt,
    string? LastUsedAt,
    string? RevokedAt,
    bool IsActive);

public sealed record CreatedAiConnectionDto(
    AiConnectionDto Connection,
    string PlainToken);

public sealed record ProposedSubtaskInput(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("due_on")] string? DueOn = null,
    [property: JsonPropertyName("priority")] int? Priority = null);

public sealed record ProposeTriageInput(
    string Summary,
    IReadOnlyList<string>? CategoryNames = null,
    int? Priority = null,
    string? DueOn = null,
    IReadOnlyList<ProposedSubtaskInput>? Subtasks = null);

public sealed record DecideProposalRequest(
    bool RejectAll = false,
    bool ApplySummary = true,
    bool ApplyPriority = true,
    bool ApplyDueOn = true,
    IReadOnlyList<string>? ConfirmedCategoryNames = null,
    IReadOnlyList<int>? ConfirmedSubtaskIndexes = null);

public sealed record ProposalDetailDto(
    string Id,
    string ItemId,
    string? ItemTitle,
    string Origin,
    string? Summary,
    IReadOnlyList<string> CategoryNames,
    int? Priority,
    string? DueOn,
    IReadOnlyList<ProposedSubtaskInput> Subtasks,
    string State,
    string? DecidedAt,
    string CreatedAt);

public sealed record DecideProposalResult(
    ProposalDetailDto Proposal,
    int SubtasksCreated);

// --- MCP Tool Output Models (untrusted external text is strictly isolated in untrusted_content) ---

public sealed record UntrustedTextEnvelope(
    [property: JsonPropertyName("warning")] string Warning,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("sender")] string? Sender,
    [property: JsonPropertyName("body")] string Body);

public sealed record UntrustedAttachmentEnvelope(
    [property: JsonPropertyName("attachment_id")] string AttachmentId,
    [property: JsonPropertyName("file_name")] string FileName,
    [property: JsonPropertyName("mime_type")] string MimeType,
    [property: JsonPropertyName("text_state")] string TextState,
    [property: JsonPropertyName("truncated")] bool Truncated,
    [property: JsonPropertyName("extracted_text")] string ExtractedText);

public sealed record AiVisibleInboxItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("source_type")] string SourceType,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("priority")] int Priority,
    [property: JsonPropertyName("due_on")] string? DueOn,
    [property: JsonPropertyName("categories")] IReadOnlyList<string> Categories,
    [property: JsonPropertyName("attachment_count")] int AttachmentCount,
    [property: JsonPropertyName("has_pending_proposal")] bool HasPendingProposal,
    [property: JsonPropertyName("created_at")] string CreatedAt,
    [property: JsonPropertyName("untrusted_content")] UntrustedTextEnvelope UntrustedContent);

public sealed record AiVisibleSubtask(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("is_closed")] bool IsClosed,
    [property: JsonPropertyName("priority")] int Priority,
    [property: JsonPropertyName("due_on")] string? DueOn);

public sealed record AiVisibleItemDetail(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("parent_id")] string? ParentId,
    [property: JsonPropertyName("source_type")] string SourceType,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("is_closed")] bool IsClosed,
    [property: JsonPropertyName("priority")] int Priority,
    [property: JsonPropertyName("due_on")] string? DueOn,
    [property: JsonPropertyName("due_time")] string? DueTime,
    [property: JsonPropertyName("ai_summary")] string? AiSummary,
    [property: JsonPropertyName("categories")] IReadOnlyList<string> Categories,
    [property: JsonPropertyName("subtasks")] IReadOnlyList<AiVisibleSubtask> Subtasks,
    [property: JsonPropertyName("created_at")] string CreatedAt,
    [property: JsonPropertyName("untrusted_content")] UntrustedTextEnvelope UntrustedContent,
    [property: JsonPropertyName("untrusted_attachments")] IReadOnlyList<UntrustedAttachmentEnvelope> UntrustedAttachments);

public sealed record AiSearchHit(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("source_type")] string SourceType,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("priority")] int Priority,
    [property: JsonPropertyName("due_on")] string? DueOn,
    [property: JsonPropertyName("untrusted_content")] UntrustedSearchSnippet UntrustedContent);

public sealed record UntrustedSearchSnippet(
    [property: JsonPropertyName("warning")] string Warning,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("sender")] string? Sender,
    [property: JsonPropertyName("snippet")] string? Snippet);

public sealed record AiPlanEntry(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("priority")] int Priority,
    [property: JsonPropertyName("due_on")] string? DueOn,
    [property: JsonPropertyName("due_time")] string? DueTime,
    [property: JsonPropertyName("untrusted_content")] UntrustedTextEnvelope UntrustedContent);

public sealed record AiDailyPlan(
    [property: JsonPropertyName("date")] string Date,
    [property: JsonPropertyName("overdue")] IReadOnlyList<AiPlanEntry> Overdue,
    [property: JsonPropertyName("for_date")] IReadOnlyList<AiPlanEntry> ForDate,
    [property: JsonPropertyName("high_priority")] IReadOnlyList<AiPlanEntry> HighPriority);

public sealed record AiReferenceData(
    [property: JsonPropertyName("categories")] IReadOnlyList<AiReferenceCategory> Categories,
    [property: JsonPropertyName("statuses")] IReadOnlyList<AiReferenceStatus> Statuses);

public sealed record AiReferenceCategory(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("allow_ai")] bool AllowAi);

public sealed record AiReferenceStatus(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("is_default")] bool IsDefault,
    [property: JsonPropertyName("is_closed")] bool IsClosed);
