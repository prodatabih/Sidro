using System.Globalization;
using System.Text.RegularExpressions;

namespace Sidro.Core;

public sealed record QuickCaptureResult(
    string Title,
    IReadOnlyList<string> CategoryIds,
    IReadOnlyList<string> CategoryNames,
    string? DueOn,
    string? DueTime,
    int Priority,
    bool IsPrivate,
    bool OpenVault);

public sealed record CategoryLookup(string Id, string Name);

public static partial class QuickCaptureParser
{
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$")]
    private static partial Regex IsoDateRegex();

    [GeneratedRegex(@"^([01]?\d|2[0-3]):([0-5]\d)$")]
    private static partial Regex TimeRegex();

    private static readonly Dictionary<string, DayOfWeek> DayNames = new(StringComparer.Ordinal)
    {
        ["pon"] = DayOfWeek.Monday,
        ["ponedjeljak"] = DayOfWeek.Monday,
        ["ponedeljak"] = DayOfWeek.Monday,
        ["mon"] = DayOfWeek.Monday,
        ["monday"] = DayOfWeek.Monday,

        ["uto"] = DayOfWeek.Tuesday,
        ["utorak"] = DayOfWeek.Tuesday,
        ["tue"] = DayOfWeek.Tuesday,
        ["tuesday"] = DayOfWeek.Tuesday,

        ["sri"] = DayOfWeek.Wednesday,
        ["srijeda"] = DayOfWeek.Wednesday,
        ["sreda"] = DayOfWeek.Wednesday,
        ["wed"] = DayOfWeek.Wednesday,
        ["wednesday"] = DayOfWeek.Wednesday,

        ["cet"] = DayOfWeek.Thursday,
        ["cetvrtak"] = DayOfWeek.Thursday,
        ["thu"] = DayOfWeek.Thursday,
        ["thursday"] = DayOfWeek.Thursday,

        ["pet"] = DayOfWeek.Friday,
        ["petak"] = DayOfWeek.Friday,
        ["fri"] = DayOfWeek.Friday,
        ["friday"] = DayOfWeek.Friday,

        ["sub"] = DayOfWeek.Saturday,
        ["subota"] = DayOfWeek.Saturday,
        ["sat"] = DayOfWeek.Saturday,
        ["saturday"] = DayOfWeek.Saturday,

        ["ned"] = DayOfWeek.Sunday,
        ["nedjelja"] = DayOfWeek.Sunday,
        ["nedelja"] = DayOfWeek.Sunday,
        ["sun"] = DayOfWeek.Sunday,
        ["sunday"] = DayOfWeek.Sunday
    };

    public static QuickCaptureResult Parse(
        string rawInput,
        IReadOnlyCollection<CategoryLookup> knownCategories,
        DateOnly? todayOverride = null)
    {
        var today = todayOverride ?? SidroTime.LocalToday();
        var trimmed = (rawInput ?? string.Empty).Trim();

        if (string.IsNullOrEmpty(trimmed))
        {
            return new QuickCaptureResult(string.Empty, [], [], null, null, 2, false, false);
        }

        // Build lookup map of folded category names -> CategoryLookup
        var categoryMap = new Dictionary<string, CategoryLookup>(StringComparer.Ordinal);
        foreach (var cat in knownCategories)
        {
            var folded = TextFolding.FoldFull(cat.Name).Replace(" ", "", StringComparison.Ordinal);
            categoryMap.TryAdd(folded, cat);
            var foldedWithSpaces = TextFolding.FoldFull(cat.Name);
            categoryMap.TryAdd(foldedWithSpaces, cat);
        }

        var parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var titleParts = new List<string>(parts.Length);
        var matchedCatIds = new List<string>();
        var matchedCatNames = new List<string>();
        var matchedCatSet = new HashSet<string>(StringComparer.Ordinal);

        string? dueOn = null;
        string? dueTime = null;
        var priority = 2;
        var isPrivate = false;
        var openVault = false;

        for (var i = 0; i < parts.Length; i++)
        {
            var token = parts[i];
            var folded = TextFolding.FoldFull(token);

            // !sef opens vault dialog; secret must NEVER be parsed or stored in this line
            if (folded == "!sef")
            {
                openVault = true;
                continue;
            }

            if (folded == "!p")
            {
                isPrivate = true;
                continue;
            }

            if (folded is "!1" or "!2" or "!3")
            {
                priority = folded[1] - '0';
                continue;
            }

            if (token.StartsWith('#') && token.Length > 1)
            {
                var catKey = TextFolding.FoldFull(token[1..]);
                if (categoryMap.TryGetValue(catKey, out var found))
                {
                    if (matchedCatSet.Add(found.Id))
                    {
                        matchedCatIds.Add(found.Id);
                        matchedCatNames.Add(found.Name);
                    }
                    continue;
                }
                // Unknown category stays part of the text per specification
                titleParts.Add(token);
                continue;
            }

            if (token.StartsWith('@') && token.Length > 1)
            {
                var dateToken = TextFolding.FoldFull(token[1..]);
                if (TryResolveDateToken(dateToken, today, out var resolvedDate))
                {
                    dueOn = SidroTime.FormatDate(resolvedDate);

                    // Check optional HH:mm immediately after @date
                    if (i + 1 < parts.Length && TryNormalizeTime(parts[i + 1], out var normalizedTime))
                    {
                        dueTime = normalizedTime;
                        i++;
                    }
                    continue;
                }

                // Unknown @token stays in text (e.g. email address or mention)
                titleParts.Add(token);
                continue;
            }

            titleParts.Add(token);
        }

        var finalTitle = openVault ? string.Empty : string.Join(' ', titleParts).Trim();

        return new QuickCaptureResult(
            Title: finalTitle,
            CategoryIds: matchedCatIds,
            CategoryNames: matchedCatNames,
            DueOn: dueOn,
            DueTime: dueTime,
            Priority: priority,
            IsPrivate: isPrivate,
            OpenVault: openVault);
    }

    private static bool TryResolveDateToken(string foldedToken, DateOnly today, out DateOnly result)
    {
        switch (foldedToken)
        {
            case "danas":
            case "today":
                result = today;
                return true;
            case "sutra":
            case "tomorrow":
                result = today.AddDays(1);
                return true;
            case "prekosutra":
                result = today.AddDays(2);
                return true;
        }

        if (DayNames.TryGetValue(foldedToken, out var targetDay))
        {
            var diff = ((int)targetDay - (int)today.DayOfWeek + 7) % 7;
            if (diff == 0) diff = 7; // next occurrence of that weekday
            result = today.AddDays(diff);
            return true;
        }

        if (IsoDateRegex().IsMatch(foldedToken) &&
            DateOnly.TryParseExact(foldedToken, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            result = parsed;
            return true;
        }

        result = default;
        return false;
    }

    private static bool TryNormalizeTime(string token, out string normalized)
    {
        var match = TimeRegex().Match(token);
        if (match.Success)
        {
            var hour = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var minute = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            normalized = $"{hour:D2}:{minute:D2}";
            return true;
        }
        normalized = string.Empty;
        return false;
    }
}
