using System.Text;
using MimeKit;
using MsgReader.Outlook;

namespace Sidro.Core.Parsing;

public sealed record ParsedAttachment(
    string FileName,
    string MimeType,
    byte[] Content);

public sealed record ParsedEmail(
    string Subject,
    string Body,
    string? SenderName,
    string? SenderEmail,
    string? ReceivedAtUtc,
    string? DateHeader,
    string? MessageId,
    IReadOnlyList<ParsedAttachment> Attachments);

public static class EmailFileParser
{
    public static ParsedEmail ParseEml(byte[] content)
    {
        using var ms = new MemoryStream(content, writable: false);
        var message = MimeMessage.Load(ms);

        var subject = string.IsNullOrWhiteSpace(message.Subject) ? "(Bez naslova)" : message.Subject.Trim();

        string? senderName = null;
        string? senderEmail = null;
        var fromMailbox = message.From.Mailboxes.FirstOrDefault();
        if (fromMailbox != null)
        {
            senderName = string.IsNullOrWhiteSpace(fromMailbox.Name) ? null : fromMailbox.Name.Trim();
            senderEmail = string.IsNullOrWhiteSpace(fromMailbox.Address) ? null : fromMailbox.Address.Trim();
        }

        string body;
        if (!string.IsNullOrWhiteSpace(message.TextBody))
        {
            body = message.TextBody.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        }
        else if (!string.IsNullOrWhiteSpace(message.HtmlBody))
        {
            body = HtmlTextCleaner.ToPlainText(message.HtmlBody);
        }
        else
        {
            body = string.Empty;
        }

        var dateHeader = message.Headers[HeaderId.Date];
        string? receivedAtUtc = message.Date != DateTimeOffset.MinValue
            ? SidroTime.FormatUtc(message.Date)
            : null;

        var messageId = message.MessageId;

        var attachments = new List<ParsedAttachment>();
        var untitledPdfIndex = 0;
        CollectAttachments(message.Body, attachments, ref untitledPdfIndex);

        return new ParsedEmail(
            Subject: subject,
            Body: body,
            SenderName: senderName,
            SenderEmail: senderEmail,
            ReceivedAtUtc: receivedAtUtc,
            DateHeader: dateHeader,
            MessageId: messageId,
            Attachments: attachments);
    }

    private static void CollectAttachments(MimeEntity? entity, List<ParsedAttachment> attachments, ref int untitledPdfIndex)
    {
        if (entity == null)
            return;

        if (entity is Multipart multipart)
        {
            foreach (var child in multipart)
            {
                CollectAttachments(child, attachments, ref untitledPdfIndex);
            }
            return;
        }

        if (entity is MessagePart msgPart && msgPart.Message != null)
        {
            using var attMs = new MemoryStream();
            msgPart.Message.WriteTo(attMs);
            var bytes = attMs.ToArray();
            if (bytes.Length > 0)
            {
                var fileName = SanitizeFileName((msgPart.Message.Subject ?? "poruka") + ".eml");
                attachments.Add(new ParsedAttachment(fileName, "message/rfc822", bytes));
            }
            return;
        }

        if (entity is MimePart part)
        {
            var mediaType = part.ContentType?.MediaType ?? string.Empty;
            var mediaSubtype = part.ContentType?.MediaSubtype ?? string.Empty;
            var rawName = part.FileName ?? part.ContentType?.Name;
            var hasFileName = !string.IsNullOrWhiteSpace(rawName);
            var isExplicitAttachment = part.IsAttachment;
            var isPdfMime = string.Equals(mediaType, "application", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(mediaSubtype, "pdf", StringComparison.OrdinalIgnoreCase);

            // Skip plain/html email bodies that are not explicit attachments and have no filename
            var isTextBody = string.Equals(mediaType, "text", StringComparison.OrdinalIgnoreCase) &&
                             (string.Equals(mediaSubtype, "plain", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(mediaSubtype, "html", StringComparison.OrdinalIgnoreCase));
            if (isTextBody && !isExplicitAttachment && !hasFileName)
                return;

            // Skip inline CID images (signature logos/icons) unless explicitly marked as attachment
            var isInlineCidImage = !isExplicitAttachment
                                   && part.ContentDisposition?.Disposition?.Equals(ContentDisposition.Inline, StringComparison.OrdinalIgnoreCase) == true
                                   && !string.IsNullOrEmpty(part.ContentId)
                                   && string.Equals(mediaType, "image", StringComparison.OrdinalIgnoreCase);
            if (isInlineCidImage)
                return;

            // Skip S/MIME detached signature metadata (smime.p7s)
            if (string.Equals(mediaType, "application", StringComparison.OrdinalIgnoreCase) &&
                (mediaSubtype.Contains("pkcs7-signature", StringComparison.OrdinalIgnoreCase) ||
                 mediaSubtype.Contains("pgp-signature", StringComparison.OrdinalIgnoreCase)))
                return;

            if (part.Content == null)
                return;

            using var attMs = new MemoryStream();
            part.Content.DecodeTo(attMs);
            var bytes = attMs.ToArray();
            if (bytes.Length == 0)
                return;

            var sniffedPdf = FileTypeSniffer.Detect(bytes) == DetectedFileType.Pdf;
            if (!isExplicitAttachment && !hasFileName && !isPdfMime && !sniffedPdf)
                return;

            var fileName = SanitizeFileName(hasFileName
                ? rawName!
                : ((isPdfMime || sniffedPdf) ? $"prilog_{++untitledPdfIndex}.pdf" : "prilog.bin"));
            var mimeType = part.ContentType?.MimeType ?? GuessMimeType(fileName);
            if (sniffedPdf)
            {
                mimeType = "application/pdf";
            }
            else if (string.Equals(mimeType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
            {
                mimeType = GuessMimeType(fileName);
            }

            attachments.Add(new ParsedAttachment(fileName, mimeType, bytes));
        }
    }

    public static ParsedEmail ParseMsg(byte[] content)
    {
        // MsgReader requires code pages encoding provider for legacy Windows charsets
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        using var ms = new MemoryStream(content, writable: false);
        using var msg = new Storage.Message(ms);

        var subject = string.IsNullOrWhiteSpace(msg.Subject) ? "(Bez naslova)" : msg.Subject.Trim();
        var senderName = string.IsNullOrWhiteSpace(msg.Sender?.DisplayName) ? null : msg.Sender.DisplayName.Trim();
        var senderEmail = string.IsNullOrWhiteSpace(msg.Sender?.Email) ? null : msg.Sender.Email.Trim();

        string body;
        if (!string.IsNullOrWhiteSpace(msg.BodyText))
        {
            body = msg.BodyText.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        }
        else if (!string.IsNullOrWhiteSpace(msg.BodyHtml))
        {
            body = HtmlTextCleaner.ToPlainText(msg.BodyHtml);
        }
        else
        {
            body = string.Empty;
        }

        string? receivedAtUtc = null;
        if (msg.ReceivedOn.HasValue)
        {
            receivedAtUtc = SidroTime.FormatUtc(msg.ReceivedOn.Value);
        }
        else if (msg.SentOn.HasValue)
        {
            receivedAtUtc = SidroTime.FormatUtc(msg.SentOn.Value);
        }

        string? messageId = msg.Headers?.MessageId;
        string? dateHeader = msg.Headers?.Date;

        var attachments = new List<ParsedAttachment>();
        if (msg.Attachments != null)
        {
            foreach (var rawAtt in msg.Attachments)
            {
                if (rawAtt is Storage.Attachment att)
                {
                    if (att.IsInline && !string.IsNullOrEmpty(att.ContentId) &&
                        (att.MimeType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ?? false))
                    {
                        continue;
                    }

                    if (att.Data is { Length: > 0 })
                    {
                        var fileName = SanitizeFileName(att.FileName ?? "prilog.bin");
                        var mimeType = !string.IsNullOrWhiteSpace(att.MimeType)
                            ? att.MimeType
                            : GuessMimeType(fileName);
                        attachments.Add(new ParsedAttachment(fileName, mimeType, att.Data));
                    }
                }
            }
        }

        return new ParsedEmail(
            Subject: subject,
            Body: body,
            SenderName: senderName,
            SenderEmail: senderEmail,
            ReceivedAtUtc: receivedAtUtc,
            DateHeader: dateHeader,
            MessageId: messageId,
            Attachments: attachments);
    }

    public static string SanitizeFileName(string fileName)
    {
        // Only keep the display name, never any directory traversal or path components
        var baseName = Path.GetFileName(fileName.Replace('\\', '/')).Trim();
        return string.IsNullOrWhiteSpace(baseName) ? "prilog.bin" : baseName;
    }

    public static string GuessMimeType(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".pdf" => "application/pdf",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".txt" => "text/plain",
            ".csv" => "text/csv",
            ".html" or ".htm" => "text/html",
            ".eml" => "message/rfc822",
            ".msg" => "application/vnd.ms-outlook",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".zip" => "application/zip",
            _ => "application/octet-stream"
        };
    }
}
