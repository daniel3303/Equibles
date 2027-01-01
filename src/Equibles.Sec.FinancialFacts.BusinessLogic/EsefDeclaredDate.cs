using System.Globalization;
using System.Text.RegularExpressions;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Reads a date by the format an inline report declares for it: ISO without one, else the day-month-year,
/// month-day-year and Danish month-name formats of the Inline XBRL transformation registry.
/// </summary>
internal static partial class EsefDeclaredDate
{
    internal const string RegistryNamespace = "http://www.xbrl.org/inlineXBRL/transformation/";

    private static readonly string[] DanishMonths =
    [
        "jan",
        "feb",
        "mar",
        "apr",
        "maj",
        "jun",
        "jul",
        "aug",
        "sep",
        "okt",
        "nov",
        "dec",
    ];

    // A year of two digits is legal in the registry, but which century it means is a guess.
    [GeneratedRegex(@"\A[^0-9]*([0-9]{1,2})[^0-9]+([0-9]{1,2})[^0-9]+([0-9]{4})[^0-9]*\z")]
    private static partial Regex Numbers();

    [GeneratedRegex(
        @"\A[^0-9]*([0-9]{1,2})[^0-9\p{L}]+(\p{L}{3})\p{L}*[^0-9\p{L}]+([0-9]{4})[^0-9]*\z"
    )]
    private static partial Regex MonthName();

    /// <summary>The date, or null for a text that does not fit its format and for a format not read here.</summary>
    internal static DateOnly? Read(string text, string format)
    {
        text = text.Trim();
        if (format == null)
            return Parse(text);
        var match = (format == "date-day-monthname-year-da" ? MonthName() : Numbers()).Match(text);
        if (!match.Success)
            return null;
        var (first, second, year) = (
            match.Groups[1].Value,
            match.Groups[2].Value,
            match.Groups[3].Value
        );
        return format switch
        {
            "date-day-month-year" => Parse(year, second, first),
            "date-month-day-year" => Parse(year, first, second),
            "date-day-monthname-year-da" => Parse(
                year,
                (Array.IndexOf(DanishMonths, second.ToLowerInvariant()) + 1).ToString(
                    CultureInfo.InvariantCulture
                ),
                first
            ),
            _ => null,
        };
    }

    private static DateOnly? Parse(string year, string month, string day) =>
        Parse($"{year}-{month.PadLeft(2, '0')}-{day.PadLeft(2, '0')}");

    private static DateOnly? Parse(string iso) =>
        DateOnly.TryParseExact(
            iso,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var date
        )
            ? date
            : null;
}
