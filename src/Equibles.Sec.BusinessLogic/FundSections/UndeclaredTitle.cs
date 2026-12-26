using System.Text.RegularExpressions;

namespace Equibles.Sec.BusinessLogic.FundSections;

/// <summary>
/// Recognizes a title that names a fund or a fund family the header does not declare: a sibling since closed, a name
/// the header writes differently, or the sponsor's name over the combined statements. Whose text follows is unknown,
/// but it is no longer the open fund's.
/// </summary>
internal static class UndeclaredTitle
{
    private const int LongestTitle = 160;
    private const string Kind = "(?:funds?|etfs?|portfolios?|series)";

    private static readonly Regex Kinds = new(
        Kind,
        RegexOptions.Compiled | RegexOptions.CultureInvariant
    );

    // Kinds of fund are headings within a schedule of investments, not names.
    private static readonly Regex General = new(
        "^(?:the|this|that|your|our|each|every|all|which|exchangetraded|mutual|moneymarket|closedend|openend|openended"
            + "|investment|investmentcompanies|private|hedge|equity|fixedincome|bond|index|other|underlying|master|feeder"
            + $"|affiliated|central|cash|registered)*{Kind}$",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant
    );

    private static readonly Regex Family = new(
        "(?:funds?|trust|series|etfs?|portfolios?)(?:i{1,3}|iv|vi{0,3})?$",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant
    );

    private static readonly Regex Word = new(
        @"\p{L}[\w'’.-]*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant
    );

    private static readonly HashSet<string> SmallWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "and",
        "of",
        "the",
        "in",
        "for",
        "to",
        "a",
        "an",
        "on",
        "by",
        "or",
        "at",
        "as",
        "with",
        "from",
    };

    /// <summary>The key of the name the line titles, without the report words after it; null when it titles none.</summary>
    public static string NameIn(string line, string key)
    {
        if (key.Length > LongestTitle || !IsTitleLine(line))
            return null;

        var end = Kinds
            .Matches(key)
            .Select(kind => kind.Index + kind.Length)
            .FirstOrDefault(index => FundReportWords.Only(key[index..]), -1);
        if (end < 0)
            return null;

        var name = key[..end];
        var isGeneral =
            General.IsMatch(name)
            || FundReportWords.Only(name)
            || name.Contains("thefund", StringComparison.Ordinal);
        return isGeneral ? null : name;
    }

    /// <summary>Whether the key ends as the name of a registrant or fund family does.</summary>
    public static bool IsFamily(string key) => Family.IsMatch(key);

    /// <summary>Whether the line is capitalized as a heading and does not close with sentence punctuation.</summary>
    public static bool IsTitleLine(string line) =>
        IsSetAsTitle(line)
        && line.TrimEnd('*', '_', ' ') is not [.., '.' or ',' or ';' or ':' or '?'];

    /// <summary>Whether every word but the small ones starts with a capital.</summary>
    public static bool IsSetAsTitle(string line)
    {
        var words = Word.Matches(FundTitleKey.WithoutMarkup(line));
        return words.Count > 0
            && words.All(word =>
                char.IsUpper(word.ValueSpan[0]) || SmallWords.Contains(word.Value)
            );
    }
}
