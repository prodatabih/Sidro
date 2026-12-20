using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sidro.Core;
using Sidro.Data;
using Sidro.Vault;

namespace Sidro.Api.Services;

public sealed record BackupSnapshotInfo(
    string Id,
    string Kind,          // daily | weekly | manual
    string CreatedAt,
    long SizeBytes,
    bool HasVaultDb,
    string Path);

public sealed record BackupRunResult(
    BackupSnapshotInfo Snapshot,
    int BlobsCopied,
    int PrunedSnapshots);

public sealed record RestoreResult(
    string SnapshotId,
    int ItemsCount,
    bool VaultRestored,
    int BlobsRestored);

/// <summary>
/// Implements Phase 10 Backup, Restore, and Readable Export:
/// - Atomic SQLite VACUUM INTO snapshots for BOTH sidro.db and sidro-vault.db
/// - Deduplicated blobs/ copy
/// - Retention: 14 daily + 8 weekly snapshots
/// - 1-click Restore (AC-18)
/// - Readable ZIP export (items.json + original-filename attachments)
/// </summary>
public sealed class BackupService
{
    public const int MaxDailyBackups = 14;
    public const int MaxWeeklyBackups = 8;

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly SidroDataOptions _dataOptions;
    private readonly VaultOptions _vaultOptions;
    private readonly SidroDbContext _db;
    private readonly ReferenceRepository _refs;
    private readonly BlobStore _blobs;

    public BackupService(
        SidroDataOptions dataOptions,
        VaultOptions vaultOptions,
        SidroDbContext db,
        ReferenceRepository refs,
        BlobStore blobs)
    {
        _dataOptions = dataOptions;
        _vaultOptions = vaultOptions;
        _db = db;
        _refs = refs;
        _blobs = blobs;
    }

    public async Task<string> GetBackupDirectoryAsync(CancellationToken ct = default)
    {
        var settings = await _refs.GetSettingsAsync(ct);
        if (settings.TryGetValue("backup_folder", out var configured) && !string.IsNullOrWhiteSpace(configured))
            return configured.Trim();

        return Path.Combine(_dataOptions.DataDirectory, "backups");
    }

    public async Task<BackupRunResult> CreateBackupAsync(string kind = "manual", string? overrideBackupDir = null, CancellationToken ct = default)
    {
        var backupRoot = string.IsNullOrWhiteSpace(overrideBackupDir)
            ? await GetBackupDirectoryAsync(ct)
            : overrideBackupDir.Trim();

        kind = kind.ToLowerInvariant() switch
        {
            "daily" => "daily",
            "weekly" => "weekly",
            _ => "manual"
        };

        var now = DateTimeOffset.UtcNow;
        var stamp = kind switch
        {
            "daily" => now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "weekly" => $"{ISOWeek.GetYear(now.UtcDateTime)}-W{ISOWeek.GetWeekOfYear(now.UtcDateTime):D2}",
            _ => now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture)
        };

        var snapDir = Path.Combine(backupRoot, kind, stamp);
        if (Directory.Exists(snapDir))
            Directory.Delete(snapDir, recursive: true);
        Directory.CreateDirectory(snapDir);

        // 1. Atomic VACUUM INTO for sidro.db
        var mainSnapPath = Path.Combine(snapDir, "sidro.db");
        await VacuumIntoAsync(_dataOptions.DbPath, mainSnapPath, ct);

        // 2. Atomic VACUUM INTO for sidro-vault.db (if present)
        var hasVault = false;
        var vaultSnapPath = Path.Combine(snapDir, "sidro-vault.db");
        if (File.Exists(_vaultOptions.VaultDbPath))
        {
            await VacuumIntoAsync(_vaultOptions.VaultDbPath, vaultSnapPath, ct);
            hasVault = true;
        }

        // 3. Copy new blobs into shared backupRoot/blobs/ (content-addressed by SHA-256)
        var blobsCopied = CopyBlobsIncremental(_dataOptions.BlobsDirectory, Path.Combine(backupRoot, "blobs"));

        // 4. Write snapshot metadata
        var metaPath = Path.Combine(snapDir, "manifest.json");
        var totalBytes = new FileInfo(mainSnapPath).Length + (hasVault ? new FileInfo(vaultSnapPath).Length : 0);
        var info = new BackupSnapshotInfo(
            Id: $"{kind}/{stamp}",
            Kind: kind,
            CreatedAt: now.ToString("O"),
            SizeBytes: totalBytes,
            HasVaultDb: hasVault,
            Path: snapDir);

        await File.WriteAllTextAsync(metaPath, JsonSerializer.Serialize(info, PrettyJson), ct);

        // 5. Enforce retention (14 daily, 8 weekly)
        var pruned = 0;
        if (kind == "daily")
            pruned += PruneOldSnapshots(Path.Combine(backupRoot, "daily"), MaxDailyBackups);
        else if (kind == "weekly")
            pruned += PruneOldSnapshots(Path.Combine(backupRoot, "weekly"), MaxWeeklyBackups);

        await _refs.SetSettingAsync("last_backup_at", now.ToString("O"), ct);
        await _refs.WriteAuditAsync("backup_created", "local", info.Id, kind, ct);

        return new BackupRunResult(info, blobsCopied, pruned);
    }

    public async Task<IReadOnlyList<BackupSnapshotInfo>> ListBackupsAsync(string? overrideBackupDir = null, CancellationToken ct = default)
    {
        var backupRoot = string.IsNullOrWhiteSpace(overrideBackupDir)
            ? await GetBackupDirectoryAsync(ct)
            : overrideBackupDir.Trim();

        if (!Directory.Exists(backupRoot))
            return [];

        var list = new List<BackupSnapshotInfo>();
        foreach (var kind in new[] { "manual", "daily", "weekly" })
        {
            var kindDir = Path.Combine(backupRoot, kind);
            if (!Directory.Exists(kindDir)) continue;

            foreach (var dir in Directory.GetDirectories(kindDir))
            {
                var mainDb = Path.Combine(dir, "sidro.db");
                if (!File.Exists(mainDb)) continue;

                var metaFile = Path.Combine(dir, "manifest.json");
                BackupSnapshotInfo? parsed = null;
                if (File.Exists(metaFile))
                {
                    try
                    {
                        parsed = JsonSerializer.Deserialize<BackupSnapshotInfo>(
                            await File.ReadAllTextAsync(metaFile, ct), PrettyJson);
                    }
                    catch { /* fallback below */ }
                }

                if (parsed != null)
                {
                    list.Add(parsed with { Path = dir });
                }
                else
                {
                    var name = Path.GetFileName(dir);
                    var vaultDb = Path.Combine(dir, "sidro-vault.db");
                    var hasVault = File.Exists(vaultDb);
                    var size = new FileInfo(mainDb).Length + (hasVault ? new FileInfo(vaultDb).Length : 0);
                    list.Add(new BackupSnapshotInfo(
                        $"{kind}/{name}", kind,
                        Directory.GetCreationTimeUtc(dir).ToString("O"),
                        size, hasVault, dir));
                }
            }
        }

        return list.OrderByDescending(b => b.CreatedAt, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Restores sidro.db, sidro-vault.db, and blobs from a backup snapshot into target directories.
    /// Can restore either into the current installation or a brand-new empty directory (AC-18).
    /// </summary>
    public static async Task<RestoreResult> RestoreSnapshotToDirectoryAsync(
        string backupRoot,
        string snapshotId,
        string targetDataDir,
        CancellationToken ct = default)
    {
        var normalizedId = snapshotId.Replace('\\', '/').Trim('/');
        if (normalizedId.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("Neispravan ID backup kopije.");

        var snapDir = Path.Combine(backupRoot, normalizedId.Replace('/', Path.DirectorySeparatorChar));
        var snapMainDb = Path.Combine(snapDir, "sidro.db");
        if (!File.Exists(snapMainDb))
            throw new FileNotFoundException($"Backup kopija '{snapshotId}' nije pronađena.");

        Directory.CreateDirectory(targetDataDir);
        var targetBlobsDir = Path.Combine(targetDataDir, "blobs");
        Directory.CreateDirectory(targetBlobsDir);

        // Release any pooled SQLite file handles before replacing DB files
        SqliteConnection.ClearAllPools();

        var targetMainDb = Path.Combine(targetDataDir, "sidro.db");
        DeleteWalShm(targetMainDb);
        File.Copy(snapMainDb, targetMainDb, overwrite: true);

        var vaultRestored = false;
        var snapVaultDb = Path.Combine(snapDir, "sidro-vault.db");
        if (File.Exists(snapVaultDb))
        {
            var targetVaultDb = Path.Combine(targetDataDir, "sidro-vault.db");
            DeleteWalShm(targetVaultDb);
            File.Copy(snapVaultDb, targetVaultDb, overwrite: true);
            vaultRestored = true;
        }

        var blobsRestored = CopyBlobsIncremental(Path.Combine(backupRoot, "blobs"), targetBlobsDir);

        // Verify restored SQLite DB opens cleanly and count items
        int itemsCount;
        await using (var conn = new SqliteConnection($"Data Source={targetMainDb};Mode=ReadWrite;"))
        {
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM items WHERE is_deleted = 0;";
            itemsCount = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        }

        return new RestoreResult(normalizedId, itemsCount, vaultRestored, blobsRestored);
    }

    public async Task<RestoreResult> RestoreIntoCurrentAsync(string snapshotId, string? overrideBackupDir = null, CancellationToken ct = default)
    {
        var backupRoot = string.IsNullOrWhiteSpace(overrideBackupDir)
            ? await GetBackupDirectoryAsync(ct)
            : overrideBackupDir.Trim();

        await _db.Database.CloseConnectionAsync();
        var result = await RestoreSnapshotToDirectoryAsync(backupRoot, snapshotId, _dataOptions.DataDirectory, ct);
        await _refs.WriteAuditAsync("backup_restored", "local", result.SnapshotId, $"items:{result.ItemsCount}", ct);
        return result;
    }

    /// <summary>
    /// Exports all active items, categories, statuses, and original attachment files into a readable ZIP archive
    /// so user data remains accessible without Sidro.
    /// </summary>
    public async Task<byte[]> ExportReadableZipAsync(CancellationToken ct = default)
    {
        var statuses = await _db.Statuses.AsNoTracking().Where(s => !s.IsDeleted).OrderBy(s => s.SortOrder).ToListAsync(ct);
        var categories = await _db.Categories.AsNoTracking().Where(c => !c.IsDeleted).OrderBy(c => c.SortOrder).ToListAsync(ct);
        var items = await _db.Items.AsNoTracking().Where(i => !i.IsDeleted).OrderByDescending(i => i.CreatedAt).ToListAsync(ct);
        var itemCats = await _db.ItemCategories.AsNoTracking().Where(ic => !ic.IsDeleted).ToListAsync(ct);
        var attachments = await _db.Attachments.AsNoTracking().Where(a => !a.IsDeleted).ToListAsync(ct);

        var statusMap = statuses.ToDictionary(s => s.Id, s => s.Name);
        var catMap = categories.ToDictionary(c => c.Id, c => c.Name);
        var catsByItem = itemCats.GroupBy(ic => ic.ItemId)
            .ToDictionary(g => g.Key, g => g.Select(x => catMap.GetValueOrDefault(x.CategoryId, x.CategoryId)).ToList());
        var attsByItem = attachments.GroupBy(a => a.ItemId).ToDictionary(g => g.Key, g => g.ToList());

        var exportDoc = new
        {
            exportedAt = SidroTime.UtcNow(),
            format = "sidro-readable-export-v3",
            statuses = statuses.Select(s => new { s.Id, s.Name, s.Color, s.IsDefault, s.IsClosed }),
            categories = categories.Select(c => new { c.Id, c.Name, c.Color, c.AllowAi, c.ParentId }),
            items = items.Select(i => new
            {
                i.Id,
                i.ParentId,
                i.Title,
                i.Body,
                i.SourceType,
                i.SourceApp,
                i.SourceUrl,
                i.SenderName,
                i.SenderEmail,
                i.ReceivedAt,
                status = statusMap.GetValueOrDefault(i.StatusId, i.StatusId),
                i.Priority,
                i.DueOn,
                i.DueTime,
                i.AiAccess,
                i.AiSummary,
                categories = catsByItem.GetValueOrDefault(i.Id) ?? [],
                attachments = (attsByItem.GetValueOrDefault(i.Id) ?? []).Select(a => new
                {
                    a.Id,
                    a.FileName,
                    a.MimeType,
                    a.SizeBytes,
                    a.Sha256,
                    a.TextState,
                    a.ExtractedText,
                    zipPath = $"attachments/{i.Id}/{SanitizeZipSegment(a.FileName)}"
                }),
                i.CreatedAt,
                i.UpdatedAt
            })
        };

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var jsonEntry = zip.CreateEntry("items.json", CompressionLevel.Optimal);
            await using (var s = jsonEntry.Open())
            {
                await JsonSerializer.SerializeAsync(s, exportDoc, PrettyJson, ct);
            }

            var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var att in attachments)
            {
                var blobStream = _blobs.OpenRead(att.Sha256);
                if (blobStream == null) continue;

                await using (blobStream)
                {
                    var safeName = SanitizeZipSegment(att.FileName);
                    var entryPath = $"attachments/{att.ItemId}/{safeName}";
                    var idx = 1;
                    while (!usedPaths.Add(entryPath))
                    {
                        var ext = Path.GetExtension(safeName);
                        var stem = Path.GetFileNameWithoutExtension(safeName);
                        entryPath = $"attachments/{att.ItemId}/{stem}_{idx++}{ext}";
                    }

                    var entry = zip.CreateEntry(entryPath, CompressionLevel.Optimal);
                    await using var dest = entry.Open();
                    await blobStream.CopyToAsync(dest, ct);
                }
            }
        }

        await _refs.WriteAuditAsync("readable_export", "local", null, $"items:{items.Count}", ct);
        return ms.ToArray();
    }

    private static async Task VacuumIntoAsync(string sourceDbPath, string destPath, CancellationToken ct)
    {
        if (File.Exists(destPath))
            File.Delete(destPath);

        var escapedDest = destPath.Replace("'", "''", StringComparison.Ordinal);
        await using var conn = new SqliteConnection($"Data Source={sourceDbPath};Mode=ReadWrite;Pooling=False;");
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"VACUUM INTO '{escapedDest}';";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static int CopyBlobsIncremental(string srcDir, string dstDir)
    {
        if (!Directory.Exists(srcDir))
            return 0;

        Directory.CreateDirectory(dstDir);
        var copied = 0;
        foreach (var file in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(srcDir, file);
            var target = Path.Combine(dstDir, rel);
            if (File.Exists(target)) continue;

            var parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            File.Copy(file, target, overwrite: false);
            copied++;
        }
        return copied;
    }

    private static int PruneOldSnapshots(string kindDir, int maxKeep)
    {
        if (!Directory.Exists(kindDir)) return 0;
        var dirs = Directory.GetDirectories(kindDir)
            .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal)
            .Skip(maxKeep)
            .ToList();

        foreach (var d in dirs)
        {
            try { Directory.Delete(d, recursive: true); } catch { /* ignore */ }
        }
        return dirs.Count;
    }

    private static void DeleteWalShm(string dbPath)
    {
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var p = dbPath + suffix;
            if (File.Exists(p))
            {
                try { File.Delete(p); } catch { /* ignore */ }
            }
        }
    }

    private static string SanitizeZipSegment(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "prilog.bin";
        var clean = Path.GetFileName(name).Replace("..", "_", StringComparison.Ordinal);
        foreach (var c in Path.GetInvalidFileNameChars())
            clean = clean.Replace(c, '_');
        return string.IsNullOrWhiteSpace(clean) ? "prilog.bin" : clean;
    }
}

/// <summary>
/// Daily & weekly automatic backup scheduler (Phase 10).
/// </summary>
public sealed class BackupBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<BackupBackgroundService> _logger;

    public BackupBackgroundService(IServiceScopeFactory scopeFactory, ILogger<BackupBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Short initial delay so startup stays instant
        await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var refs = scope.ServiceProvider.GetRequiredService<ReferenceRepository>();
                var settings = await refs.GetSettingsAsync(stoppingToken);

                var enabled = settings.GetValueOrDefault("backup_enabled", "true") == "true";
                if (enabled)
                {
                    var backup = scope.ServiceProvider.GetRequiredService<BackupService>();
                    var existing = await backup.ListBackupsAsync(ct: stoppingToken);
                    var todayId = $"daily/{DateTimeOffset.UtcNow:yyyy-MM-dd}";
                    if (!existing.Any(b => b.Id == todayId))
                    {
                        await backup.CreateBackupAsync("daily", ct: stoppingToken);
                    }

                    var now = DateTimeOffset.UtcNow.UtcDateTime;
                    var weekId = $"weekly/{ISOWeek.GetYear(now)}-W{ISOWeek.GetWeekOfYear(now):D2}";
                    if (!existing.Any(b => b.Id == weekId))
                    {
                        await backup.CreateBackupAsync("weekly", ct: stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Automatski backup nije uspio u ovom ciklusu.");
            }

            await Task.Delay(TimeSpan.FromHours(6), stoppingToken);
        }
    }
}
