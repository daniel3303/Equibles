using System.Globalization;
using System.Text.RegularExpressions;

namespace Equibles.Sec.HostedService.Helpers;

/// <summary>
/// Reads the end date of a fee waiver from the free text filers put in that tag. Only text that is
/// one date, written once or repeated, is a date: any other wording can make the date conditional.
/// </summary>
internal static partial class WaiverEndDate
{
    private static readonly string[] Formats =
    [
        "yyyy-M-d",
        "MMMM d yyyy",
        "MMM d yyyy",
        "M/d/yyyy",
        "M/d/yy",
    ];

    [GeneratedRegex(
        @"(?<month>[A-Za-z]{3,9})\.?\s*(?<day>\d{1,2})\s*,?\s*(?<year>\d{4})(?!\d)"
            + @"|(?<!\d)(?<day>\d{1,2})\s+(?<month>[A-Za-z]{3,9})\s+(?<year>\d{4})(?!\d)"
            + @"|(?<!\d)(?<numeric>\d{4}-\d{1,2}-\d{1,2}|\d{1,2}/\d{1,2}/(?:\d{4}|\d{2}))(?!\d)",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex DatePattern();

    internal static DateOnly? Parse(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (DatePattern().Replace(value, "").Any(char.IsLetterOrDigit))
            return null;
        var dates = DatePattern().Matches(value).Select(ToDate).Distinct().ToList();
        return dates.Count == 1 ? dates[0] : null;
    }

    private static DateOnly? ToDate(Match match)
    {
        var text = match.Groups["numeric"].Success
            ? match.Groups["numeric"].Value
            : $"{match.Groups["month"].Value} {match.Groups["day"].Value} {match.Groups["year"].Value}";
        return DateOnly.TryParseExact(
            text,
            Formats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var date
        )
            ? date
            : null;
    }
}
