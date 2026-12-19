using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace Sidro.Core.Parsing;

public static partial class HtmlTextCleaner
{
    private static readonly HashSet<string> RemovedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "noscript", "head", "svg", "canvas", "iframe", "object", "embed"
    };

    private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "br", "tr", "li", "h1", "h2", "h3", "h4", "h5", "h6", "blockquote", "pre", "hr", "section", "article", "header", "footer"
    };

    [GeneratedRegex(@"[ \t]+\n")]
    private static partial Regex TrailingSpacesRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ExcessiveNewlinesRegex();

    [GeneratedRegex(@"[ \t]{2,}")]
    private static partial Regex MultiSpaceRegex();

    /// <summary>
    /// Converts HTML to clean plain text while removing scripts, styles, and embedded images.
    /// Quoted replies and signatures are intentionally preserved per Sidro v3 specification.
    /// </summary>
    public static string ToPlainText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return string.Empty;

        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var sb = new StringBuilder(html.Length / 2);
        Walk(doc.DocumentNode, sb);

        var text = WebUtility.HtmlDecode(sb.ToString());
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal)
                   .Replace('\r', '\n')
                   .Replace('\u00A0', ' ');

        text = TrailingSpacesRegex().Replace(text, "\n");
        text = MultiSpaceRegex().Replace(text, " ");
        text = ExcessiveNewlinesRegex().Replace(text, "\n\n");

        return text.Trim();
    }

    private static void Walk(HtmlNode node, StringBuilder sb)
    {
        if (node.NodeType == HtmlNodeType.Comment)
            return;

        if (node.NodeType == HtmlNodeType.Element)
        {
            if (RemovedTags.Contains(node.Name))
                return;

            // Skip embedded images (inline data URIs or cid images)
            if (string.Equals(node.Name, "img", StringComparison.OrdinalIgnoreCase))
                return;

            if (string.Equals(node.Name, "br", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append('\n');
                return;
            }

            if (BlockTags.Contains(node.Name) && sb.Length > 0 && sb[^1] != '\n')
            {
                sb.Append('\n');
            }
        }
        else if (node.NodeType == HtmlNodeType.Text)
        {
            var raw = node.InnerText;
            if (!string.IsNullOrEmpty(raw))
            {
                sb.Append(raw);
            }
            return;
        }

        foreach (var child in node.ChildNodes)
        {
            Walk(child, sb);
        }

        if (node.NodeType == HtmlNodeType.Element && BlockTags.Contains(node.Name) && sb.Length > 0 && sb[^1] != '\n')
        {
            sb.Append('\n');
        }
    }
}
