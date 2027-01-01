using System.Globalization;
using System.Text.RegularExpressions;

namespace Equibles.Fred.Repositories.Releases;

/// <summary>The period a publisher's schedule states for a release, such as "October 2026" or "third quarter 2026".</summary>
internal static partial class StatedPeriod
{
    private static readonly string[] Quarters = ["first", "second", "third", "fourth"];

    /// <summary>The first day of the month or quarter, which dates its observation; null for any other wording.</summary>
    public static DateOnly? FirstDay(string stated)
    {
        var text = stated?.Trim();
        if (
            DateOnly.TryParseExact(
                text,
                "MMMM yyyy",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var month
            )
        )
            return month;
        if (text == null || Quarter().Match(text) is not { Success: true } quarter)
            return null;
        var index = Array.IndexOf(Quarters, quarter.Groups["ordinal"].Value.ToLowerInvariant());
        return new DateOnly(
            int.Parse(quarter.Groups["year"].Value, CultureInfo.InvariantCulture),
            index * 3 + 1,
            1
        );
    }

    [GeneratedRegex(
        "^(?<ordinal>first|second|third|fourth) quarter (?<year>[12][0-9]{3})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex Quarter();
}
