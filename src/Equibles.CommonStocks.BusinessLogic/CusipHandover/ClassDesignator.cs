using System.Text.RegularExpressions;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// The whole class or series a title names. <see cref="CusipClassReading.Letter"/> is
/// empty both when a title names no class and when nobody could read one; here the first is empty and
/// the second null.
/// </summary>
internal static partial class ClassDesignator
{
    // Of the holders behind the titles: enough name one class, and nearly nobody another.
    private const double NamedAtLeast = 0.5;
    private const double OtherwiseAtMost = 0.1;

    /// <summary>"A", "AA", "II" or "A-12".</summary>
    public static bool IsValid(string designator) => Whole().IsMatch(designator);

    /// <summary>Reads a title in words, as a registration or an ownership filing states it.</summary>
    public static string OfTitle(string title, ListedSecurityType kind)
    {
        if (string.IsNullOrWhiteSpace(title))
            return null;
        var named = Read(Named().Matches(title.ToUpperInvariant()));
        // The series can be that of the preferred share a right attached to the common one buys.
        return
            kind == ListedSecurityType.CommonShares
            && named is { Length: > 0 }
            && Rider().IsMatch(title)
            ? null
            : named is "" && Qualified().IsMatch(title) ? null
            : named;
    }

    /// <summary>Whether a title says anything of a receipt, or of the shares behind one.</summary>
    public static bool MentionsReceipt(string title) => Receipt().IsMatch(title);

    /// <summary>
    /// Whether a title names American depositary shares; null when it is blank or mentions a receipt
    /// without saying that.
    /// </summary>
    public static bool? IsReceipt(string title) =>
        string.IsNullOrWhiteSpace(title) ? null
        : AmericanReceipt().IsMatch(title) ? true
        : MentionsReceipt(title) ? null
        : false;

    /// <summary>Reads the titles 13F filers give one number, which abbreviate.</summary>
    public static string OfFiledTitles(IEnumerable<FiledTitleCount> common, int minimumFilers)
    {
        var titles = common
            .Select(title =>
            {
                var words = title.Title.ToUpperInvariant();
                var named = Read(Abbreviated().Matches(words));
                return (
                    Designator: named is "" && Qualified().IsMatch(words) ? null : named,
                    title.Holders
                );
            })
            .ToList();
        var total = titles.Sum(title => title.Holders);
        if (total < minimumFilers)
            return null;
        int Holders(Func<string, bool> of) =>
            titles.Where(title => of(title.Designator)).Sum(title => title.Holders);
        var top = titles
            .Where(title => title.Designator is { Length: > 0 })
            .GroupBy(title => title.Designator)
            .MaxBy(group => group.Sum(title => title.Holders))
            ?.Key;
        if (top != null && Holders(named => named == top) >= NamedAtLeast * total)
            return Holders(named => named != top && named != "") <= OtherwiseAtMost * total
                ? top
                : null;
        return Holders(named => named != "") <= OtherwiseAtMost * total ? string.Empty : null;
    }

    private static string Read(IEnumerable<Match> matches)
    {
        var named = matches.Select(match => match.Groups["named"].Value).Distinct().ToList();
        return named.Count == 0 ? string.Empty
            : named.Count == 1 && IsValid(named[0]) ? named[0]
            : null;
    }

    // A letter, one repeated, a number or a Roman numeral, each with a subclass.
    [GeneratedRegex(@"\A(?:([A-Z])\1{0,2}|[IVX]{2,5}|[0-9]{1,3})(?:-[A-Z0-9]{1,3})?\z")]
    private static partial Regex Whole();

    // Nothing is captured after a class that is followed by another ("Class A and B", "Class A/B").
    [GeneratedRegex(
        @"\b(?:CLASS(?:ES)?|SERIES)\b(?:\s+(?<named>[A-Z0-9]+(?:-[A-Z0-9]+)*)(?![A-Z0-9-])(?!\s*[/&+]|\s+(?:AND|OR)\s+[A-Z0-9]\b))?"
    )]
    private static partial Regex Named();

    [GeneratedRegex(
        @"\b(?:CLASS|CL|SERIES|SER)\b(?:\s+(?<named>[A-Z0-9]+(?:-[A-Z0-9]+)*)(?![A-Z0-9-])(?!\s*[/&+]))?|\b(?:CLASS|CL|SERIES|SER)(?<named>[A-Z0-9])\b"
    )]
    private static partial Regex Abbreviated();

    [GeneratedRegex(
        @"\b(?:preferred|preference|rights?|warrants?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex Rider();

    [GeneratedRegex(
        @"\bdeposit[ao]ry\b|\bad[rs]s?\b|\bspon(?:sored)?\b|\bamerican dep",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex Receipt();

    [GeneratedRegex(
        @"\bamerican\s+deposit[ao]ry\b|\bad[rs]s?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex AmericanReceipt();

    // A class that has no letter: "Non-Voting Common Stock", "COM SUB VTG", "Tracking Stock".
    [GeneratedRegex(
        @"\bvot(?:ing|e|es)?\b|\bvtg\b|\bnon-?v|\bsubordinate|\btracking\b|\bfounders?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex Qualified();
}
