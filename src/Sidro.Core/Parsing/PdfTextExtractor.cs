using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace Sidro.Core.Parsing;

public sealed record PdfExtractionResult(
    string ExtractedText,
    int TotalPages,
    IReadOnlyList<int> PagesNeedingOcr);

public static class PdfTextExtractor
{
    public const int MinCharsPerPageWithoutOcr = 20;
    public const int MaxExtractedTextBytes = 2 * 1024 * 1024; // 2 MB cap per Sidro v3 spec

    public static PdfExtractionResult ExtractText(byte[] pdfBytes)
    {
        using var ms = new MemoryStream(pdfBytes, writable: false);
        using var document = PdfDocument.Open(ms);

        var sb = new StringBuilder();
        var pagesNeedingOcr = new List<int>();
        var totalPages = document.NumberOfPages;

        for (var pageNumber = 1; pageNumber <= totalPages; pageNumber++)
        {
            var page = document.GetPage(pageNumber);
            var text = ContentOrderTextExtractor.GetText(page)?.Trim() ?? string.Empty;

            var meaningfulChars = text.Count(c => !char.IsWhiteSpace(c));
            if (meaningfulChars < MinCharsPerPageWithoutOcr)
            {
                pagesNeedingOcr.Add(pageNumber);
            }
            else
            {
                if (sb.Length > 0)
                    sb.Append("\n\n");
                sb.Append(text);
            }

            if (Encoding.UTF8.GetByteCount(sb.ToString()) >= MaxExtractedTextBytes)
                break;
        }

        return new PdfExtractionResult(
            ExtractedText: TruncateToUtf8Bytes(sb.ToString(), MaxExtractedTextBytes),
            TotalPages: totalPages,
            PagesNeedingOcr: pagesNeedingOcr);
    }

    public static string TruncateToUtf8Bytes(string text, int maxBytes)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes)
            return text;

        // Walk back to a valid UTF-8 boundary
        var len = maxBytes;
        while (len > 0 && (bytes[len] & 0xC0) == 0x80)
            len--;

        return Encoding.UTF8.GetString(bytes, 0, len);
    }
}
