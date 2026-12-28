using System.Globalization;
using System.Text;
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

    /// <summary>
    /// The class a title names, in words or abbreviated: empty when it names none, null when it names
    /// several or one that cannot be read in full.
    /// </summary>
    public static string OfTitle(string title, ListedSecurityType kind)
    {
        if (Fold(title) is not { Length: > 0 } folded)
            return null;
        var named = Read(folded);
        // The series can be that of the preferred share a right attached to the common one buys.
        return
            kind == ListedSecurityType.CommonShares
            && named is { Length: > 0 }
            && Rider().IsMatch(folded)
            ? null
            : named;
    }

    /// <summary>Whether a title says anything of a receipt, or of the shares behind one.</summary>
    public static bool MentionsReceipt(string title) => Receipt().IsMatch(Fold(title) ?? title);

    /// <summary>
    /// Whether a title names American depositary shares; null when it is blank or mentions a receipt
    /// without saying that.
    /// </summary>
    public static bool? IsReceipt(string title) =>
        Fold(title) is not { Length: > 0 } folded ? null
        : AmericanReceipt().IsMatch(folded) ? true
        : Receipt().IsMatch(folded) ? null
        : false;

    /// <summary>Reads the titles 13F filers give one number, which abbreviate.</summary>
    public static string OfFiledTitles(IEnumerable<FiledTitleCount> common, int minimumFilers)
    {
        var titles = common
            .Select(title =>
                (
                    Designator: Fold(title.Title) is { Length: > 0 } folded ? Read(folded) : null,
                    title.Holders
                )
            )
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

    // Every class word has to lead to one whole class, the same each time, and no letter may stand
    // beside the shares without one ("Class A and B", "COM -A-"). Whatever is left over is not known.
    private static string Read(string folded)
    {
        var words = folded.ToUpperInvariant();
        var rest = new StringBuilder(folded);
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in ClassWord().Matches(words))
        {
            if (match.Groups["several"].Success)
                return null;
            var glued = match.Groups["glued"];
            var designator = glued.Success ? glued.Value : match.Groups["named"].Value;
            // "CLA" is a class; "CLEAN" and "SERVICE" are other words.
            if (glued.Success && !match.Groups["whole"].Success && !IsValid(designator))
                continue;
            var after = words[(match.Index + match.Length)..];
            if (
                !IsValid(designator)
                || !Ended().IsMatch(after)
                || Next().Match(after) is { Success: true } next
                    && IsValid(next.Groups["next"].Value)
            )
                return null;
            named.Add(designator);
            for (var index = match.Index; index < match.Index + match.Length; index++)
                rest[index] = '#';
        }
        if (
            named.Count > 1
            || LoneLetter()
                .Matches(rest.ToString())
                .Any(match => !named.Contains(match.Groups["letter"].Value.ToUpperInvariant()))
        )
            return null;
        return named.Count == 1 ? named.Single()
            : Qualified().IsMatch(folded) ? null
            : string.Empty;
    }

    // One spelling for the dashes, spaces and letters typography varies; null for broken text.
    private static string Fold(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return null;
        string compatible;
        try
        {
            compatible = title.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            return null;
        }
        var folded = new StringBuilder(compatible.Length);
        foreach (var letter in compatible)
        {
            var category = char.GetUnicodeCategory(letter);
            if (category == UnicodeCategory.Format)
                continue;
            if (char.IsWhiteSpace(letter) || letter == '_')
            {
                if (folded.Length > 0 && folded[^1] != ' ')
                    folded.Append(' ');
                continue;
            }
            folded.Append(
                category == UnicodeCategory.DashPunctuation || letter == '\u2212' ? '-'
                : letter is '\u2018' or '\u2019' ? '\''
                : letter
            );
        }
        return folded.ToString().TrimEnd();
    }

    // A letter, one repeated, a number or a Roman numeral, each with a subclass.
    [GeneratedRegex(@"\A(?:([A-Z])\1{0,2}|[IVX]{2,5}|[0-9]{1,3})(?:-[A-Z0-9]{1,3})?\z")]
    private static partial Regex Whole();

    [GeneratedRegex(
        @"\b(?:(?<several>CLASSES|CLS|SERS)\b|(?:(?<whole>CLASS|SERIES)|CL|SER)(?:\b\.? *(?<named>\w[\w-]*)?|(?<glued>\w[\w-]*)))"
    )]
    private static partial Regex ClassWord();

    // Not "A/B", "A--1" or "A.1".
    [GeneratedRegex(@"\A(?:\z|[ ,;:()\]""']|\.(?: |\z))")]
    private static partial Regex Ended();

    // "A and B", "A, B and C", "A - 12", "I through V".
    [GeneratedRegex(
        @"\A[ ,;:(]*(?:(?:AND/OR|AND|OR|TO|THRU|THROUGH)[ ,]+|[-/&+][ ,]*)?(?<next>\w[\w-]*)"
    )]
    private static partial Regex Next();

    // Initials ("U.S.") and "Moody's" are no class, and "A" is one only as a capital at the shares.
    [GeneratedRegex(
        @"(?<![\w.'])(?<letter>(?i:[B-Z]|[IVX]{2,5}))(?![\w.'])"
            + @"|(?<![\w.'])(?<letter>A)(?=[- ]+(?i:SHARES?|SHS?|ORD(?:INARY)?|COM(?:MON)?|STOCK|STK)\b)"
            + @"|\b(?i:SHARES?|SHS?|STOCK|STK|COM(?:MON)?|ORD(?:INARY)?)[- ]+(?<letter>A)(?![\w.'])",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex LoneLetter();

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
