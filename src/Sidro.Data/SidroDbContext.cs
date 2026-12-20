using Microsoft.EntityFrameworkCore;
using Sidro.Core.Entities;

namespace Sidro.Data;

public sealed class SidroDbContext : DbContext
{
    public SidroDbContext(DbContextOptions<SidroDbContext> options) : base(options)
    {
    }

    public DbSet<StatusEntity> Statuses => Set<StatusEntity>();
    public DbSet<CategoryEntity> Categories => Set<CategoryEntity>();
    public DbSet<ItemEntity> Items => Set<ItemEntity>();
    public DbSet<ItemCategoryEntity> ItemCategories => Set<ItemCategoryEntity>();
    public DbSet<AttachmentEntity> Attachments => Set<AttachmentEntity>();
    public DbSet<AiProposalEntity> AiProposals => Set<AiProposalEntity>();
    public DbSet<PrivacyRuleEntity> PrivacyRules => Set<PrivacyRuleEntity>();

    public DbSet<SyncStateEntity> SyncStates => Set<SyncStateEntity>();
    public DbSet<BlobStateEntity> BlobStates => Set<BlobStateEntity>();
    public DbSet<OcrQueueEntity> OcrQueue => Set<OcrQueueEntity>();
    public DbSet<AuditLogEntity> AuditLogs => Set<AuditLogEntity>();
    public DbSet<SettingEntity> Settings => Set<SettingEntity>();
    public DbSet<FailedIngestEntity> FailedIngests => Set<FailedIngestEntity>();
    public DbSet<AiConnectionEntity> AiConnections => Set<AiConnectionEntity>();
    public DbSet<DeviceEntity> Devices => Set<DeviceEntity>();
    public DbSet<SyncSeqEntity> SyncSeqs => Set<SyncSeqEntity>();
    public DbSet<ConflictLogEntity> ConflictLogs => Set<ConflictLogEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ConfigureSyncColumns<StatusEntity>(modelBuilder.Entity<StatusEntity>().ToTable("statuses"));
        modelBuilder.Entity<StatusEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Name).HasColumnName("name").IsRequired();
            e.Property(x => x.Color).HasColumnName("color").IsRequired();
            e.Property(x => x.IsDefault).HasColumnName("is_default");
            e.Property(x => x.IsClosed).HasColumnName("is_closed");
            e.Property(x => x.SortOrder).HasColumnName("sort_order");
        });

        ConfigureSyncColumns<CategoryEntity>(modelBuilder.Entity<CategoryEntity>().ToTable("categories"));
        modelBuilder.Entity<CategoryEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Name).HasColumnName("name").IsRequired();
            e.Property(x => x.Color).HasColumnName("color").IsRequired();
            e.Property(x => x.AllowAi).HasColumnName("allow_ai");
            e.Property(x => x.ParentId).HasColumnName("parent_id");
            e.Property(x => x.SortOrder).HasColumnName("sort_order");
        });

        ConfigureSyncColumns<ItemEntity>(modelBuilder.Entity<ItemEntity>().ToTable("items"));
        modelBuilder.Entity<ItemEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.ParentId).HasColumnName("parent_id");
            e.Property(x => x.Title).HasColumnName("title").IsRequired();
            e.Property(x => x.Body).HasColumnName("body").IsRequired();
            e.Property(x => x.SourceType).HasColumnName("source_type").IsRequired();
            e.Property(x => x.SourceApp).HasColumnName("source_app");
            e.Property(x => x.SourceRef).HasColumnName("source_ref");
            e.Property(x => x.SourceUrl).HasColumnName("source_url");
            e.Property(x => x.SenderName).HasColumnName("sender_name");
            e.Property(x => x.SenderEmail).HasColumnName("sender_email");
            e.Property(x => x.ReceivedAt).HasColumnName("received_at");
            e.Property(x => x.StatusId).HasColumnName("status_id").IsRequired();
            e.Property(x => x.Priority).HasColumnName("priority");
            e.Property(x => x.DueOn).HasColumnName("due_on");
            e.Property(x => x.DueTime).HasColumnName("due_time");
            e.Property(x => x.AiAccess).HasColumnName("ai_access").IsRequired();
            e.Property(x => x.AiAccessWhy).HasColumnName("ai_access_why");
            e.Property(x => x.AiSummary).HasColumnName("ai_summary");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();

            e.HasMany(x => x.ItemCategories).WithOne().HasForeignKey(x => x.ItemId);
            e.HasMany(x => x.Attachments).WithOne().HasForeignKey(x => x.ItemId);
        });

        ConfigureSyncColumns<ItemCategoryEntity>(modelBuilder.Entity<ItemCategoryEntity>().ToTable("item_categories"));
        modelBuilder.Entity<ItemCategoryEntity>(e =>
        {
            e.HasKey(x => new { x.ItemId, x.CategoryId });
            e.Property(x => x.ItemId).HasColumnName("item_id");
            e.Property(x => x.CategoryId).HasColumnName("category_id");
        });

        ConfigureSyncColumns<AttachmentEntity>(modelBuilder.Entity<AttachmentEntity>().ToTable("attachments"));
        modelBuilder.Entity<AttachmentEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.ItemId).HasColumnName("item_id").IsRequired();
            e.Property(x => x.FileName).HasColumnName("file_name").IsRequired();
            e.Property(x => x.MimeType).HasColumnName("mime_type").IsRequired();
            e.Property(x => x.SizeBytes).HasColumnName("size_bytes");
            e.Property(x => x.Sha256).HasColumnName("sha256").IsRequired();
            e.Property(x => x.TextState).HasColumnName("text_state").IsRequired();
            e.Property(x => x.ExtractedText).HasColumnName("extracted_text").IsRequired();
            e.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        });

        ConfigureSyncColumns<AiProposalEntity>(modelBuilder.Entity<AiProposalEntity>().ToTable("ai_proposals"));
        modelBuilder.Entity<AiProposalEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.ItemId).HasColumnName("item_id").IsRequired();
            e.Property(x => x.Origin).HasColumnName("origin").IsRequired();
            e.Property(x => x.Summary).HasColumnName("summary");
            e.Property(x => x.CategoriesJson).HasColumnName("categories_json").IsRequired();
            e.Property(x => x.Priority).HasColumnName("priority");
            e.Property(x => x.DueOn).HasColumnName("due_on");
            e.Property(x => x.SubtasksJson).HasColumnName("subtasks_json").IsRequired();
            e.Property(x => x.State).HasColumnName("state").IsRequired();
            e.Property(x => x.DecidedAt).HasColumnName("decided_at");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        });

        ConfigureSyncColumns<PrivacyRuleEntity>(modelBuilder.Entity<PrivacyRuleEntity>().ToTable("privacy_rules"));
        modelBuilder.Entity<PrivacyRuleEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.MatchType).HasColumnName("match_type").IsRequired();
            e.Property(x => x.Pattern).HasColumnName("pattern").IsRequired();
            e.Property(x => x.AiAccess).HasColumnName("ai_access").IsRequired();
        });

        modelBuilder.Entity<SyncStateEntity>(e =>
        {
            e.ToTable("sync_state");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.DeviceId).HasColumnName("device_id").IsRequired();
            e.Property(x => x.ServerUrl).HasColumnName("server_url");
            e.Property(x => x.LastPullSeq).HasColumnName("last_pull_seq");
            e.Property(x => x.SchemaVersion).HasColumnName("schema_version");
        });

        modelBuilder.Entity<BlobStateEntity>(e =>
        {
            e.ToTable("blob_state");
            e.HasKey(x => x.Sha256);
            e.Property(x => x.Sha256).HasColumnName("sha256");
            e.Property(x => x.Present).HasColumnName("present");
            e.Property(x => x.SizeBytes).HasColumnName("size_bytes");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsRequired();
        });

        modelBuilder.Entity<OcrQueueEntity>(e =>
        {
            e.ToTable("ocr_queue");
            e.HasKey(x => x.AttachmentId);
            e.Property(x => x.AttachmentId).HasColumnName("attachment_id");
            e.Property(x => x.ItemId).HasColumnName("item_id").IsRequired();
            e.Property(x => x.Sha256).HasColumnName("sha256").IsRequired();
            e.Property(x => x.MimeType).HasColumnName("mime_type").IsRequired();
            e.Property(x => x.State).HasColumnName("state").IsRequired();
            e.Property(x => x.Attempts).HasColumnName("attempts");
            e.Property(x => x.LastError).HasColumnName("last_error");
            e.Property(x => x.EnqueuedAt).HasColumnName("enqueued_at").IsRequired();
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        });

        modelBuilder.Entity<AuditLogEntity>(e =>
        {
            e.ToTable("audit_log");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            e.Property(x => x.Timestamp).HasColumnName("timestamp").IsRequired();
            e.Property(x => x.EventType).HasColumnName("event_type").IsRequired();
            e.Property(x => x.Actor).HasColumnName("actor").IsRequired();
            e.Property(x => x.TargetId).HasColumnName("target_id");
            e.Property(x => x.Detail).HasColumnName("detail");
        });

        modelBuilder.Entity<SettingEntity>(e =>
        {
            e.ToTable("settings");
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasColumnName("key");
            e.Property(x => x.Value).HasColumnName("value").IsRequired();
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsRequired();
        });

        modelBuilder.Entity<FailedIngestEntity>(e =>
        {
            e.ToTable("failed_ingests");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.FileName).HasColumnName("file_name").IsRequired();
            e.Property(x => x.SourceApp).HasColumnName("source_app").IsRequired();
            e.Property(x => x.Reason).HasColumnName("reason").IsRequired();
            e.Property(x => x.StoredPath).HasColumnName("stored_path");
            e.Property(x => x.IsPrivate).HasColumnName("is_private");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
            e.Property(x => x.Resolved).HasColumnName("resolved");
        });

        modelBuilder.Entity<AiConnectionEntity>(e =>
        {
            e.ToTable("ai_connections");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Name).HasColumnName("name").IsRequired();
            e.Property(x => x.TokenHash).HasColumnName("token_hash").IsRequired();
            e.Property(x => x.Scopes).HasColumnName("scopes").IsRequired();
            e.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at").IsRequired();
            e.Property(x => x.LastUsedAt).HasColumnName("last_used_at");
            e.Property(x => x.RevokedAt).HasColumnName("revoked_at");
        });

        modelBuilder.Entity<DeviceEntity>(e =>
        {
            e.ToTable("devices");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Name).HasColumnName("name").IsRequired();
            e.Property(x => x.Platform).HasColumnName("platform").IsRequired();
            e.Property(x => x.TokenHash).HasColumnName("token_hash").IsRequired();
            e.Property(x => x.LastPullSeq).HasColumnName("last_pull_seq");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
            e.Property(x => x.LastSeenAt).HasColumnName("last_seen_at");
            e.Property(x => x.RevokedAt).HasColumnName("revoked_at");
        });

        modelBuilder.Entity<SyncSeqEntity>(e =>
        {
            e.ToTable("sync_seq");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.NextSeq).HasColumnName("next_seq");
        });

        modelBuilder.Entity<ConflictLogEntity>(e =>
        {
            e.ToTable("conflict_log");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.TableName).HasColumnName("table_name").IsRequired();
            e.Property(x => x.RowId).HasColumnName("row_id").IsRequired();
            e.Property(x => x.WinnerJson).HasColumnName("winner_json").IsRequired();
            e.Property(x => x.LoserJson).HasColumnName("loser_json").IsRequired();
            e.Property(x => x.WinnerDevice).HasColumnName("winner_device").IsRequired();
            e.Property(x => x.LoserDevice).HasColumnName("loser_device").IsRequired();
            e.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
            e.Property(x => x.RestoredAt).HasColumnName("restored_at");
        });
    }

    private static void ConfigureSyncColumns<T>(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<T> e)
        where T : SyncEntity
    {
        e.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsRequired();
        e.Property(x => x.UpdatedBy).HasColumnName("updated_by").IsRequired();
        e.Property(x => x.IsDeleted).HasColumnName("is_deleted");
        e.Property(x => x.ServerSeq).HasColumnName("server_seq");
        e.Property(x => x.Dirty).HasColumnName("dirty");
    }
}
