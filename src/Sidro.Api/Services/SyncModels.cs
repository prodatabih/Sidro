using System.Text.Json;

namespace Sidro.Api.Services;

public static class SyncTables
{
    public const string Statuses = "statuses";
    public const string Categories = "categories";
    public const string Items = "items";
    public const string ItemCategories = "item_categories";
    public const string Attachments = "attachments";
    public const string AiProposals = "ai_proposals";
    public const string PrivacyRules = "privacy_rules";
    public const string VaultMeta = "vault_meta";
    public const string VaultItems = "vault_items";
}

public sealed record SyncRowEnvelope(
    string Table,
    string RowId,
    long? BaseSeq,
    long? ServerSeq,
    string UpdatedAt,
    string UpdatedBy,
    bool IsDeleted,
    JsonElement Data);

public sealed record SyncPushRequest(
    int SchemaVersion,
    string DeviceId,
    IReadOnlyList<SyncRowEnvelope> Rows);

public sealed record SyncPushAck(
    string Table,
    string RowId,
    string Status,       // accepted | superseded | rejected_vault_meta
    long? ServerSeq,
    string? ConflictId);

public sealed record SyncPushResponse(
    int SchemaVersion,
    long ServerTimeSeq,
    IReadOnlyList<SyncPushAck> Results);

public sealed record SyncPullResponse(
    int SchemaVersion,
    long NextSince,
    bool HasMore,
    IReadOnlyList<SyncRowEnvelope> Rows);

public sealed record ConflictDto(
    string Id,
    string TableName,
    string RowId,
    string WinnerDevice,
    string LoserDevice,
    string WinnerJson,
    string LoserJson,
    string CreatedAt,
    string? RestoredAt);

public sealed record SyncStatusDto(
    bool Enabled,
    string Mode,
    string? ServerUrl,
    string DeviceId,
    long LastPullSeq,
    int PendingChanges,
    int MissingBlobs,
    int OpenConflicts,
    string? LastSyncAt,
    string? LastError);

public sealed record SyncRunSummary(
    int PushedAccepted,
    int PushedSuperseded,
    int PulledApplied,
    int BlobsUploaded,
    int BlobsDownloaded,
    long LastPullSeq);
