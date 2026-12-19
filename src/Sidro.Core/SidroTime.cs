using System.Globalization;

namespace Sidro.Core;

public static class SidroTime
{
    public const string UtcFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
    public const string DateFormat = "yyyy-MM-dd";
    public const string TimeFormat = "HH:mm";

    public static string UtcNow() => FormatUtc(DateTimeOffset.UtcNow);

    public static string FormatUtc(DateTimeOffset value) =>
        value.ToUniversalTime().ToString(UtcFormat, CultureInfo.InvariantCulture);

    public static string FormatUtc(DateTime value) =>
        DateTime.SpecifyKind(value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value, DateTimeKind.Utc)
            .ToString(UtcFormat, CultureInfo.InvariantCulture);

    public static DateOnly LocalToday() => DateOnly.FromDateTime(DateTime.Now);

    public static string FormatDate(DateOnly date) =>
        date.ToString(DateFormat, CultureInfo.InvariantCulture);

    public static bool TryParseDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    public static bool TryParseTime(string? value, out TimeOnly time) =>
        TimeOnly.TryParseExact(value, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
}
