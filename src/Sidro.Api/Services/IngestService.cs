using System.Threading.Channels;
using Sidro.Core;
using Sidro.Core.Entities;
using Sidro.Core.Parsing;
using Sidro.Data;
using Sidro.Data.Models;

namespace Sidro.Api.Services;

public sealed class OcrSignal
{
    private readonly Channel<string> _channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false
    });

    public void Notify(string attachmentId) => _channel.Writer.TryWrite(attachmentId);
    public ChannelReader<string> Reader => _channel.Reader;
}

public sealed record FileIngestOutcome(
    bool Success,
    int StatusCode,
    string? ErrorCode,
    string? ErrorMessage,
    IngestResult? Result);

public sealed record EmailJsonIngestInput(
    string Title,
    string Body,
    string? SenderName,
    string? SenderEmail,
    string? ReceivedAt,
    string? MessageId,
    string? SourceUrl,
    string? SourceApp,
    bool Private);

public sealed class IngestService
{
    public const long MaxFileSizeBytes = 50L * 1024 * 1024; // 50 MB per Sidro v3 spec

    private readonly ItemRepository _items;
    private readonly ReferenceRepository _refs;
    private readonly BlobStore _blobs;
    private readonly SidroDataOptions _options;
    private readonly OcrSignal _ocrSignal;
    private readonly ILogger<IngestService> _logger;

    public IngestService(
        ItemRepository items,
        ReferenceRepository refs,
        BlobStore blobs,
        SidroDataOptions options,
        OcrSignal ocrSignal,
        ILogger<IngestService> logger)
    {
        _items = items;
        _refs = refs;
        _blobs = blobs;
        _options = options;
        _ocrSignal = ocrSignal;
        _logger = logger;
    }

    public async Task<FileIngestOutcome> IngestFileAsync(
        byte[] content,
        string originalFileName,
        string sourceApp,
        bool isPrivate,
        string? sourceUrl = null,
        CancellationToken ct = default)
    {
        var safeFileName = EmailFileParser.SanitizeFileName(originalFileName);

        if (content.LongLength > MaxFileSizeBytes)
        {
            await RecordFailureAsync(safeFileName, sourceApp, "Fajl prelazi ograničenje od 50 MB.", null, isPrivate, ct);
            return new FileIngestOutcome(false, StatusCodes.Status413PayloadTooLarge, "file_too_large", "Fajl je veći od 50 MB.", null);
        }

        if (content.Length == 0)
        {
            await RecordFailureAsync(safeFileName, sourceApp, "Fajl je prazan.", null, isPrivate, ct);
            return new FileIngestOutcome(false, StatusCodes.Status415UnsupportedMediaType, "empty_file", "Fajl je prazan.", null);
        }

        var detected = FileTypeSniffer.Detect(content);
        if (detected == DetectedFileType.Unsupported)
        {
            var savedPath = await SaveFailedCopyAsync(content, safeFileName, ct);
            await RecordFailureAsync(safeFileName, sourceApp, "Nepodržan format fajla (očekuje se .eml, .msg ili .pdf).", savedPath, isPrivate, ct);
            return new FileIngestOutcome(false, StatusCodes.Status415UnsupportedMediaType, "unsupported_media_type", "Nepodržan format fajla. Podržani su .eml, .msg i .pdf.", null);
        }

        try
        {
            IngestItemInput ingestInput;

            if (detected == DetectedFileType.Pdf)
            {
                var (sha256, sizeBytes) = await _blobs.SaveAsync(content, ct);
                var (itemId, sourceRef) = SidroIds.ForStandalonePdf(sha256);
                var title = Path.GetFileNameWithoutExtension(safeFileName);
                if (string.IsNullOrWhiteSpace(title)) title = safeFileName;

                ingestInput = new IngestItemInput(
                    Id: itemId,
                    SourceRef: sourceRef,
                    SourceType: SourceTypes.Pdf,
                    SourceApp: sourceApp,
                    Title: title,
                    Body: string.Empty,
                    SourceUrl: sourceUrl,
                    SenderName: null,
                    SenderEmail: null,
                    ReceivedAt: null,
                    IsPrivate: isPrivate,
                    Attachments:
                    [
                        new IngestAttachmentInput(safeFileName, "application/pdf", sizeBytes, sha256, NeedsTextExtraction: true)
                    ]);
            }
            else
            {
                var parsed = detected == DetectedFileType.Msg
                    ? EmailFileParser.ParseMsg(content)
                    : EmailFileParser.ParseEml(content);

                var (itemId, sourceRef) = SidroIds.ForEmail(
                    parsed.MessageId,
                    parsed.SenderEmail,
                    parsed.Subject,
                    parsed.DateHeader,
                    parsed.Body);

                var attInputs = new List<IngestAttachmentInput>(parsed.Attachments.Count);
                foreach (var att in parsed.Attachments)
                {
                    var (sha256, sizeBytes) = await _blobs.SaveAsync(att.Content, ct);
                    var needsText = IsExtractableAttachment(att.MimeType, att.FileName, att.Content);
                    attInputs.Add(new IngestAttachmentInput(att.FileName, att.MimeType, sizeBytes, sha256, needsText));
                }

                ingestInput = new IngestItemInput(
                    Id: itemId,
                    SourceRef: sourceRef,
                    SourceType: SourceTypes.Email,
                    SourceApp: sourceApp,
                    Title: parsed.Subject,
                    Body: parsed.Body,
                    SourceUrl: sourceUrl,
                    SenderName: parsed.SenderName,
                    SenderEmail: parsed.SenderEmail,
                    ReceivedAt: parsed.ReceivedAtUtc,
                    IsPrivate: isPrivate,
                    Attachments: attInputs);
            }

            var result = await _items.UpsertIngestedAsync(ingestInput, ct);

            // Wake OCR worker immediately for any pending attachments
            foreach (var att in result.Item.Attachments.Where(a => a.TextState == AttachmentTextStates.Pending))
            {
                _ocrSignal.Notify(att.Id);
            }

            _logger.LogInformation("Ingest succeeded: type={SourceType}, app={SourceApp}, duplicate={Duplicate}, attachments={AttCount}",
                ingestInput.SourceType, sourceApp, result.Duplicate, result.AttachmentsAdded);

            var statusCode = result.Duplicate ? StatusCodes.Status200OK : StatusCodes.Status201Created;
            return new FileIngestOutcome(true, statusCode, null, null, result);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Ingest failed for file type {DetectedType} from {SourceApp}", detected, sourceApp);
            var savedPath = await SaveFailedCopyAsync(content, safeFileName, ct);
            await RecordFailureAsync(safeFileName, sourceApp, $"Greška pri obradi fajla: {ex.Message}", savedPath, isPrivate, ct);
            return new FileIngestOutcome(false, StatusCodes.Status422UnprocessableEntity, "parse_failed", "Fajl nije moguće obraditi (oštećen ili neispravan format).", null);
        }
    }

    public async Task<FileIngestOutcome> IngestEmailJsonAsync(
        EmailJsonIngestInput input,
        IReadOnlyList<ParsedAttachment>? attachments = null,
        CancellationToken ct = default)
    {
        var title = string.IsNullOrWhiteSpace(input.Title) ? "(Bez naslova)" : input.Title.Trim();
        var body = input.Body ?? string.Empty;

        var (itemId, sourceRef) = SidroIds.ForEmail(
            input.MessageId,
            input.SenderEmail,
            title,
            input.ReceivedAt,
            body);

        var attInputs = new List<IngestAttachmentInput>();
        if (attachments != null)
        {
            foreach (var att in attachments)
            {
                if (att.Content.Length == 0 || att.Content.LongLength > MaxFileSizeBytes)
                    continue;
                var safeName = EmailFileParser.SanitizeFileName(att.FileName);
                var mimeType = string.IsNullOrWhiteSpace(att.MimeType) || att.MimeType == "application/octet-stream"
                    ? EmailFileParser.GuessMimeType(safeName)
                    : att.MimeType;
                var (sha256, sizeBytes) = await _blobs.SaveAsync(att.Content, ct);
                var needsText = IsExtractableAttachment(mimeType, safeName, att.Content);
                attInputs.Add(new IngestAttachmentInput(safeName, mimeType, sizeBytes, sha256, needsText));
            }
        }

        var bodyWithNote = string.IsNullOrWhiteSpace(body) && attInputs.Count == 0
            ? "[Nepotpun unos iz ekstenzije — prilozi nisu preuzeti]"
            : body;

        var ingestInput = new IngestItemInput(
            Id: itemId,
            SourceRef: sourceRef,
            SourceType: SourceTypes.Email,
            SourceApp: string.IsNullOrWhiteSpace(input.SourceApp) ? SourceApps.Ext : input.SourceApp,
            Title: title,
            Body: bodyWithNote,
            SourceUrl: input.SourceUrl,
            SenderName: input.SenderName,
            SenderEmail: input.SenderEmail,
            ReceivedAt: input.ReceivedAt,
            IsPrivate: input.Private,
            Attachments: attInputs);

        var result = await _items.UpsertIngestedAsync(ingestInput, ct);

        foreach (var att in result.Item.Attachments.Where(a => a.TextState == AttachmentTextStates.Pending))
        {
            _ocrSignal.Notify(att.Id);
        }

        var statusCode = result.Duplicate ? StatusCodes.Status200OK : StatusCodes.Status201Created;
        return new FileIngestOutcome(true, statusCode, null, null, result);
    }

    private static bool IsExtractableAttachment(string mimeType, string fileName, byte[] content)
    {
        if (string.Equals(mimeType, "application/pdf", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ||
            FileTypeSniffer.Detect(content) == DetectedFileType.Pdf)
        {
            return true;
        }

        if (mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return mimeType is "image/png" or "image/jpeg" or "image/tiff" or "image/bmp" or "image/webp";
        }

        if (mimeType.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private async Task<string?> SaveFailedCopyAsync(byte[] content, string fileName, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(_options.FailedDirectory);
            var safeName = $"{SidroIds.NewManualId()}_{fileName}";
            var path = Path.Combine(_options.FailedDirectory, safeName);
            await File.WriteAllBytesAsync(path, content, ct);
            return path;
        }
        catch
        {
            return null;
        }
    }

    private async Task RecordFailureAsync(string fileName, string sourceApp, string reason, string? storedPath, bool isPrivate, CancellationToken ct)
    {
        try
        {
            await _refs.RecordFailedIngestAsync(fileName, sourceApp, reason, storedPath, isPrivate, ct);
        }
        catch
        {
            // Don't mask original failure
        }
    }
}
