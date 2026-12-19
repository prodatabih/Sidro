using System.Text;

namespace Sidro.Core.Parsing;

public enum DetectedFileType
{
    Unsupported,
    Pdf,
    Msg,
    Eml
}

public static class FileTypeSniffer
{
    private static readonly byte[] PdfMagic = "%PDF-"u8.ToArray();
    private static readonly byte[] OleMagic = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    private static readonly string[] EmlHeaderPrefixes =
    [
        "from:", "to:", "subject:", "date:", "message-id:",
        "mime-version:", "received:", "return-path:", "delivered-to:",
        "content-type:", "dkim-signature:", "x-"
    ];

    /// <summary>
    /// Detects file type strictly from content (magic bytes / RFC 5322 headers), never from filename extension.
    /// </summary>
    public static DetectedFileType Detect(ReadOnlySpan<byte> content)
    {
        if (content.Length < 5)
            return DetectedFileType.Unsupported;

        // Check PDF magic (%PDF- within first 1024 bytes per PDF spec)
        var pdfSearchLen = Math.Min(content.Length, 1024);
        if (content[..pdfSearchLen].IndexOf(PdfMagic) >= 0)
            return DetectedFileType.Pdf;

        // Check OLE2 Compound File Binary magic for Outlook .msg
        if (content.Length >= OleMagic.Length && content[..OleMagic.Length].SequenceEqual(OleMagic))
            return DetectedFileType.Msg;

        // Check RFC 5322 / MIME headers for .eml
        var sampleLen = Math.Min(content.Length, 4096);
        var sample = content[..sampleLen];

        // Reject binary files with null bytes in header area
        if (sample.IndexOf((byte)0) >= 0)
            return DetectedFileType.Unsupported;

        // Strip UTF-8 BOM if present
        if (sample.Length >= 3 && sample[0] == 0xEF && sample[1] == 0xBB && sample[2] == 0xBF)
        {
            sample = sample[3..];
        }

        var headerText = Encoding.UTF8.GetString(sample);
        var lines = headerText.Split('\n');
        var headerMatches = 0;

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0)
                break; // end of headers

            // Folded continuation line
            if (line[0] is ' ' or '\t')
                continue;

            var lower = line.ToLowerInvariant();
            foreach (var prefix in EmlHeaderPrefixes)
            {
                if (lower.StartsWith(prefix, StringComparison.Ordinal))
                {
                    headerMatches++;
                    break;
                }
            }
        }

        return headerMatches >= 2 ? DetectedFileType.Eml : DetectedFileType.Unsupported;
    }
}
