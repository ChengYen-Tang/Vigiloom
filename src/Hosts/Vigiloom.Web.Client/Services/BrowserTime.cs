using System.Globalization;

namespace Vigiloom.Web.Client.Services;

/// <summary>Convert instants at the UI boundary only. Query windows always use UTC.</summary>
public sealed class BrowserTime(TimeZoneInfo zone)
{
    public const string CookieName = "vigiloom.timezone";
    public string Label => zone.Id;

    public static BrowserTime FromId(string? id) =>
        new(id is { Length: > 0 and <= 128 } && !id.StartsWith('/') &&
            id.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '_' or '-' or '+') &&
            TimeZoneInfo.TryFindSystemTimeZoneById(id, out TimeZoneInfo? found) ? found : TimeZoneInfo.Utc);

    public string Format(DateTimeOffset? value, string pattern = "MM/dd HH:mm") =>
        value is { } instant ? TimeZoneInfo.ConvertTime(instant, zone).ToString(pattern, CultureInfo.CurrentUICulture) : "—";

    public DateOnly Day(DateTimeOffset instant) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);

    public DateTimeOffset StartOfDay(DateOnly day)
    {
        DateTime midnight = day.ToDateTime(TimeOnly.MinValue);
        // Some zones advance their clocks at midnight.
        while (zone.IsInvalidTime(midnight)) midnight = midnight.AddMinutes(1);
        return ToUtc(midnight, false);
    }

    public string Input(DateTimeOffset value, bool seconds = false) =>
        TimeZoneInfo.ConvertTime(value, zone).ToString(seconds ? "yyyy-MM-dd'T'HH:mm:ss" : "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture);

    public static string Link(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public bool TryRead(string? text, DateTimeOffset fallback, out DateTimeOffset utc, bool end = false)
    {
        utc = fallback;
        if (text is null) return true;
        bool absolute = text.EndsWith('Z');
        if (!DateTime.TryParseExact(absolute ? text[..^1] : text, ["yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime wall)) return false;
        if (!absolute && zone.IsInvalidTime(wall)) return false;
        utc = absolute ? new DateTimeOffset(wall, TimeSpan.Zero) : ToUtc(wall, end);
        return true;
    }

    private DateTimeOffset ToUtc(DateTime wall, bool end)
    {
        if (!zone.IsAmbiguousTime(wall)) return TimeZoneInfo.ConvertTimeToUtc(wall, zone);
        // Include both occurrences of a repeated hour in a user-entered range.
        TimeSpan[] offsets = zone.GetAmbiguousTimeOffsets(wall);
        return new DateTimeOffset(wall, end ? offsets.Min() : offsets.Max()).ToUniversalTime();
    }
}
