using System.Text.RegularExpressions;

namespace Equibles.Core.Extensions;

/// <summary>
/// Reads the calendar day of an XML Schema date. The type allows a time zone after the day
/// (<c>2026-09-08-05:00</c>, <c>2026-09-08Z</c>), which .NET's date parsers refuse.
/// </summary>
public static partial class XmlCalendarDate
{
    [GeneratedRegex(
        @"^(\d{4}-\d{2}-\d{2})(?:Z|[+-](?:(?:0\d|1[0-3]):[0-5]\d|14:00))$",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex ZonedDate();

    /// <summary>
    /// The trimmed text without a valid zone, for the caller to parse in its own formats; any other
    /// text comes back as it is, so a malformed zone is still refused. The day stays the one
    /// written: converting it to another zone could move a trade to the day before.
    /// </summary>
    public static string WithoutZone(string value)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text))
            return text;
        var zoned = ZonedDate().Match(text);
        return zoned.Success ? zoned.Groups[1].Value : text;
    }
}
