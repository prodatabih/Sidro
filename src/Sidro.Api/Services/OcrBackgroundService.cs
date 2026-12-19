using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using PDFtoImage;
using Sidro.Core;
using Sidro.Core.Entities;
using Sidro.Core.Parsing;
using Sidro.Data;
using Tesseract;

namespace Sidro.Api.Services;

public interface IOcrEngine
{
    Task<string> RecognizeImageAsync(byte[] pngBytes, string languages, CancellationToken ct = default);
}

public sealed class TesseractOcrEngine : IOcrEngine
{
    private readonly SidroDataOptions _options;
    private readonly ILogger<TesseractOcrEngine> _logger;

    public TesseractOcrEngine(SidroDataOptions options, ILogger<TesseractOcrEngine> logger)
    {
        _options = options;
        _logger = logger;
    }

    public async Task<string> RecognizeImageAsync(byte[] pngBytes, string languages, CancellationToken ct = default)
    {
        var tessdataDir = ResolveTessdataDirectory();
        var effectiveLangs = ResolveAvailableLanguages(tessdataDir, languages);

        // 1. Try in-process TesseractEngine first (primary path on Windows with bundled tessdata)
        if (!string.IsNullOrEmpty(tessdataDir) && !string.IsNullOrEmpty(effectiveLangs))
        {
            try
            {
                return await Task.Run(() =>
                {
                    using var engine = new TesseractEngine(tessdataDir, effectiveLangs, EngineMode.Default);
                    using var img = Pix.LoadFromMemory(pngBytes);
                    using var page = engine.Process(img);
                    return page.GetText()?.Trim() ?? string.Empty;
                }, ct);
            }
            catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException or BadImageFormatException or TesseractException)
            {
                _logger.LogDebug(ex, "In-process Tesseract unavailable; falling back to tesseract CLI.");
            }
        }

        // 2. Fallback to system tesseract CLI (works reliably on Linux / Docker / systems with tesseract installed)
        return await RunTesseractCliAsync(pngBytes, tessdataDir, effectiveLangs ?? "eng", ct);
    }

    private string? ResolveTessdataDirectory()
    {
        var candidates = new[]
        {
            _options.TessdataDirectory,
            Path.Combine(AppContext.BaseDirectory, "tessdata"),
            Path.Combine(_options.DataDirectory, "tessdata"),
            "/usr/share/tesseract-ocr/5/tessdata",
            "/usr/share/tesseract-ocr/4.00/tessdata",
            "/usr/share/tessdata"
        };

        foreach (var dir in candidates)
        {
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) &&
                Directory.EnumerateFiles(dir, "*.traineddata").Any())
            {
                return dir;
            }
        }

        return null;
    }

    private static string? ResolveAvailableLanguages(string? tessdataDir, string requestedLanguages)
    {
        if (string.IsNullOrWhiteSpace(tessdataDir) || !Directory.Exists(tessdataDir))
            return null;

        var requested = requestedLanguages.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var available = requested
            .Where(lang => File.Exists(Path.Combine(tessdataDir, $"{lang}.traineddata")))
            .ToList();

        if (available.Count > 0)
            return string.Join('+', available);

        var any = Directory.EnumerateFiles(tessdataDir, "*.traineddata")
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .FirstOrDefault();

        return any;
    }

    private static async Task<string> RunTesseractCliAsync(byte[] pngBytes, string? tessdataDir, string langs, CancellationToken ct)
    {
        var tempImg = Path.Combine(Path.GetTempPath(), $"sidro_ocr_{Guid.NewGuid():N}.png");
        try
        {
            await File.WriteAllBytesAsync(tempImg, pngBytes, ct);

            var psi = new ProcessStartInfo
            {
                FileName = "tesseract",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add(tempImg);
            psi.ArgumentList.Add("stdout");
            psi.ArgumentList.Add("-l");
            psi.ArgumentList.Add(langs);
            if (!string.IsNullOrEmpty(tessdataDir))
            {
                psi.ArgumentList.Add("--tessdata-dir");
                psi.ArgumentList.Add(tessdataDir);
            }

            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Nije moguće pokrenuti Tesseract OCR.");

            var outputTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);

            var output = await outputTask;
            var err = await errTask;

            if (proc.ExitCode != 0)
            {
                throw new InvalidOperationException($"Tesseract greška ({proc.ExitCode}): {err.Trim()}");
            }

            return output.Trim();
        }
        finally
        {
            try { if (File.Exists(tempImg)) File.Delete(tempImg); } catch { /* ignore */ }
        }
    }
}

public sealed class OcrBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly BlobStore _blobs;
    private readonly IOcrEngine _ocrEngine;
    private readonly OcrSignal _signal;
    private readonly ILogger<OcrBackgroundService> _logger;

    public OcrBackgroundService(
        IServiceScopeFactory scopeFactory,
        BlobStore blobs,
        IOcrEngine ocrEngine,
        OcrSignal signal,
        ILogger<OcrBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _blobs = blobs;
        _ocrEngine = ocrEngine;
        _signal = signal;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Initial sweep for any pending jobs from previous run
        await ProcessAllPendingAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                delayCts.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    await _signal.Reader.WaitToReadAsync(delayCts.Token);
                    while (_signal.Reader.TryRead(out _)) { }
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    // Periodic sweep timeout
                }

                await ProcessAllPendingAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in OCR background loop.");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    public async Task ProcessAllPendingAsync(CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SidroDbContext>();
            var itemRepo = scope.ServiceProvider.GetRequiredService<ItemRepository>();

            var job = await db.OcrQueue
                .Where(q => q.State == "pending")
                .OrderBy(q => q.EnqueuedAt)
                .FirstOrDefaultAsync(ct);

            if (job == null)
                break;

            job.State = "processing";
            job.Attempts++;
            job.UpdatedAt = SidroTime.UtcNow();
            await db.SaveChangesAsync(ct);

            await ProcessSingleJobAsync(job, db, itemRepo, ct);
        }
    }

    private async Task ProcessSingleJobAsync(OcrQueueEntity job, SidroDbContext db, ItemRepository itemRepo, CancellationToken ct)
    {
        try
        {
            var bytes = await _blobs.ReadAsync(job.Sha256, ct);
            if (bytes == null)
            {
                await itemRepo.UpdateAttachmentTextAsync(job.AttachmentId, AttachmentTextStates.Failed, string.Empty, "Sadržaj priloga nije pronađen na disku.", ct);
                return;
            }

            var langSetting = await db.Settings.AsNoTracking()
                .Where(s => s.Key == "ocr_languages")
                .Select(s => s.Value)
                .FirstOrDefaultAsync(ct) ?? "bos+hrv+srp_latn+eng";

            if (job.MimeType.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
            {
                var rawText = PdfTextExtractor.TruncateToUtf8Bytes(Encoding.UTF8.GetString(bytes), PdfTextExtractor.MaxExtractedTextBytes);
                await itemRepo.UpdateAttachmentTextAsync(job.AttachmentId, AttachmentTextStates.Text, rawText, null, ct);
                return;
            }

            if (job.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                var ocrText = await _ocrEngine.RecognizeImageAsync(bytes, langSetting, ct);
                var capped = PdfTextExtractor.TruncateToUtf8Bytes(ocrText, PdfTextExtractor.MaxExtractedTextBytes);
                await itemRepo.UpdateAttachmentTextAsync(job.AttachmentId, AttachmentTextStates.Ocr, capped, null, ct);
                return;
            }

            // PDF path: extract embedded text first via PdfPig, then OCR pages with < 20 chars
            var pdfResult = PdfTextExtractor.ExtractText(bytes);
            if (pdfResult.PagesNeedingOcr.Count == 0)
            {
                await itemRepo.UpdateAttachmentTextAsync(job.AttachmentId, AttachmentTextStates.Text, pdfResult.ExtractedText, null, ct);
                return;
            }

            var combined = new StringBuilder(pdfResult.ExtractedText);
            var ocrUsed = false;
            var ocrErrors = new List<string>();

            foreach (var pageNum in pdfResult.PagesNeedingOcr)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var pngStream = new MemoryStream();
                    // PDFtoImage uses 0-based page index
                    Conversion.SavePng(pngStream, bytes, page: pageNum - 1, options: new RenderOptions(Dpi: 250));
                    var pageText = await _ocrEngine.RecognizeImageAsync(pngStream.ToArray(), langSetting, ct);
                    if (!string.IsNullOrWhiteSpace(pageText))
                    {
                        if (combined.Length > 0) combined.Append("\n\n");
                        combined.Append(pageText);
                        ocrUsed = true;
                    }
                }
                catch (Exception ex)
                {
                    ocrErrors.Add($"Stranica {pageNum}: {ex.Message}");
                }

                if (Encoding.UTF8.GetByteCount(combined.ToString()) >= PdfTextExtractor.MaxExtractedTextBytes)
                    break;
            }

            var finalText = PdfTextExtractor.TruncateToUtf8Bytes(combined.ToString(), PdfTextExtractor.MaxExtractedTextBytes);

            if (ocrUsed)
            {
                await itemRepo.UpdateAttachmentTextAsync(job.AttachmentId, AttachmentTextStates.Ocr, finalText, null, ct);
            }
            else if (!string.IsNullOrWhiteSpace(finalText))
            {
                await itemRepo.UpdateAttachmentTextAsync(job.AttachmentId, AttachmentTextStates.Text, finalText, null, ct);
            }
            else if (ocrErrors.Count > 0)
            {
                var errMsg = string.Join("; ", ocrErrors.Take(3));
                _logger.LogWarning("OCR failed for attachment {AttachmentId}: {Error}", job.AttachmentId, errMsg);
                await itemRepo.UpdateAttachmentTextAsync(job.AttachmentId, AttachmentTextStates.Failed, string.Empty, errMsg, ct);
            }
            else
            {
                // Scanned PDF with no recognizable text
                await itemRepo.UpdateAttachmentTextAsync(job.AttachmentId, AttachmentTextStates.Ocr, string.Empty, null, ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Attachment text extraction failed for {AttachmentId}", job.AttachmentId);
            await itemRepo.UpdateAttachmentTextAsync(job.AttachmentId, AttachmentTextStates.Failed, string.Empty, ex.Message, ct);
        }
    }
}
