using System.Collections.Concurrent;
using Sidro.Core.Entities;
using Sidro.Data;

namespace Sidro.Api.Services;

public sealed class WatchedFolderService : BackgroundService
{
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".eml", ".msg", ".pdf"
    };

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<WatchedFolderService> _logger;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    private FileSystemWatcher? _watcher;
    private string? _currentFolder;

    public WatchedFolderService(IServiceScopeFactory scopeFactory, ILogger<WatchedFolderService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RefreshWatcherAsync(stoppingToken);
                if (!string.IsNullOrEmpty(_currentFolder) && Directory.Exists(_currentFolder))
                {
                    await ScanExistingFilesAsync(_currentFolder, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Watched folder sweep error.");
            }

            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        }

        DisposeWatcher();
    }

    private async Task RefreshWatcherAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var refs = scope.ServiceProvider.GetRequiredService<ReferenceRepository>();
        var settings = await refs.GetSettingsAsync(ct);

        var enabled = !string.Equals(settings.GetValueOrDefault("watched_folder_enabled", "true"), "false", StringComparison.OrdinalIgnoreCase);
        var folder = settings.GetValueOrDefault("watched_folder", string.Empty).Trim();

        if (!enabled || string.IsNullOrWhiteSpace(folder))
        {
            DisposeWatcher();
            _currentFolder = null;
            return;
        }

        if (string.Equals(folder, _currentFolder, StringComparison.OrdinalIgnoreCase) && _watcher != null)
            return;

        DisposeWatcher();

        try
        {
            Directory.CreateDirectory(folder);
            _currentFolder = folder;

            _watcher = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
                EnableRaisingEvents = true
            };

            _watcher.Created += (_, e) => _ = HandleFileEventAsync(e.FullPath);
            _watcher.Renamed += (_, e) => _ = HandleFileEventAsync(e.FullPath);

            _logger.LogInformation("Watched folder active: {Folder}", folder);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not initialize watched folder {Folder}", folder);
            _currentFolder = null;
        }
    }

    private async Task ScanExistingFilesAsync(string folder, CancellationToken ct)
    {
        foreach (var path in Directory.EnumerateFiles(folder))
        {
            if (ct.IsCancellationRequested) break;
            if (!AllowedExtensions.Contains(Path.GetExtension(path))) continue;
            await HandleFileEventAsync(path, ct);
        }
    }

    private async Task HandleFileEventAsync(string fullPath, CancellationToken ct = default)
    {
        if (!AllowedExtensions.Contains(Path.GetExtension(fullPath)))
            return;

        if (!_inFlight.TryAdd(fullPath, DateTimeOffset.UtcNow))
            return;

        try
        {
            // Wait briefly for OS / Outlook / Browser to finish writing the file
            byte[]? bytes = null;
            for (var attempt = 0; attempt < 8; attempt++)
            {
                if (!File.Exists(fullPath)) return;
                await Task.Delay(350, ct);

                try
                {
                    bytes = await File.ReadAllBytesAsync(fullPath, ct);
                    if (bytes.Length > 0) break;
                }
                catch (IOException)
                {
                    // File still locked by writer
                }
            }

            if (bytes == null || bytes.Length == 0)
                return;

            var fileName = Path.GetFileName(fullPath);

            using var scope = _scopeFactory.CreateScope();
            var ingest = scope.ServiceProvider.GetRequiredService<IngestService>();
            var outcome = await ingest.IngestFileAsync(bytes, fileName, SourceApps.WatchedFolder, isPrivate: false, ct: ct);

            var baseDir = Path.GetDirectoryName(fullPath)!;
            var targetSubDir = outcome.Success ? "Obrađeno" : "Neuspjelo";
            var destDir = Path.Combine(baseDir, targetSubDir);
            Directory.CreateDirectory(destDir);

            var destPath = Path.Combine(destDir, fileName);
            if (File.Exists(destPath))
            {
                var stem = Path.GetFileNameWithoutExtension(fileName);
                var ext = Path.GetExtension(fileName);
                destPath = Path.Combine(destDir, $"{stem}_{DateTime.Now:yyyyMMdd_HHmmss}{ext}");
            }

            File.Move(fullPath, destPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error processing watched folder file {FileName}", Path.GetFileName(fullPath));
        }
        finally
        {
            _inFlight.TryRemove(fullPath, out _);
        }
    }

    private void DisposeWatcher()
    {
        if (_watcher != null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
            _watcher = null;
        }
    }
}
