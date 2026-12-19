using System.Globalization;
using System.Text;

namespace Sidro.Core;

public static class TextFolding
{
    /// <summary>
    /// Normalizes text for SQLite FTS5 indexing and querying:
    /// lowercases and converts đ/Đ to d (unicode61 remove_diacritics 2 handles č, ć, š, ž automatically,
    /// but treats đ as a distinct letter).
    /// </summary>
    public static string Fold(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        var lowered = input.ToLowerInvariant();
        if (!lowered.Contains('đ'))
            return lowered;

        return lowered.Replace("đ", "d", StringComparison.Ordinal);
    }

    /// <summary>
    /// Full diacritic folding (č/ć->c, š->s, ž->z, đ->d, lowercase) for in-memory matching
    /// such as category names and parser tokens.
    /// </summary>
    public static string FoldFull(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        var folded = Fold(input).Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(folded.Length);
        foreach (var ch in folded)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(ch);
            }
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>
    /// Builds a safe SQLite FTS5 MATCH expression from raw user input.
    /// Bare tokens become prefix queries ("token"*), quoted segments become exact phrases ("exact phrase").
    /// All FTS5 operators and special characters are safely escaped.
    /// </summary>
    public static string BuildFtsQuery(string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
            return string.Empty;

        var folded = Fold(rawQuery.Trim());
        var terms = new List<string>();
        var i = 0;

        while (i < folded.Length)
        {
            while (i < folded.Length && char.IsWhiteSpace(folded[i]))
                i++;

            if (i >= folded.Length)
                break;

            if (folded[i] == '"')
            {
                i++;
                var start = i;
                while (i < folded.Length && folded[i] != '"')
                    i++;

                var phrase = folded[start..i].Trim();
                if (i < folded.Length && folded[i] == '"')
                    i++;

                var cleanedPhrase = CleanFtsPhrase(phrase);
                if (!string.IsNullOrEmpty(cleanedPhrase))
                {
                    terms.Add($"\"{cleanedPhrase}\"");
                }
            }
            else
            {
                var start = i;
                while (i < folded.Length && !char.IsWhiteSpace(folded[i]) && folded[i] != '"')
                    i++;

                var token = folded[start..i];
                var cleanedTokens = ExtractFtsWordTokens(token);
                foreach (var w in cleanedTokens)
                {
                    terms.Add($"\"{w}\"*");
                }
            }
        }

        return string.Join(' ', terms);
    }

    private static string CleanFtsPhrase(string phrase)
    {
        var words = ExtractFtsWordTokens(phrase);
        return string.Join(' ', words);
    }

    private static List<string> ExtractFtsWordTokens(string input)
    {
        var words = new List<string>();
        var current = new StringBuilder();

        foreach (var ch in input)
        {
            if (char.IsLetterOrDigit(ch))
            {
                current.Append(ch);
            }
            else if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }

        if (current.Length > 0)
        {
            words.Add(current.ToString());
        }

        return words;
    }
}
