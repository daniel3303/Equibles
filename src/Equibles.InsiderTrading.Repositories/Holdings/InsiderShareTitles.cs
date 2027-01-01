using System.Text.RegularExpressions;

namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>
/// Whether a row of the actual-share table reports common shares. Filers also list preferred stock,
/// depositary shares over preferred stock, special voting shares, phantom stock and rights to
/// future shares there, which are no part of the common share count. The title is the filing's own
/// statement of the class.
/// </summary>
public static partial class InsiderShareTitles
{
    /// <summary>
    /// The class a title states ("A" for Class A or Series A, "NONVOTING"), or empty when it states
    /// none. Two titles that state different classes never report one block.
    /// </summary>
    public static string Designation(string title) =>
        string.Join(
            ' ',
            Designations(InsiderHolderNames.Words(title)).Order(StringComparer.Ordinal)
        );

    internal static HashSet<string> Designations(string words)
    {
        var stated = Class().Matches(words).Select(match => match.Groups[1].Value).ToHashSet();
        if (NonVoting().IsMatch(words))
            stated.Add("NONVOTING");
        return stated;
    }

    /// <summary>
    /// Whether words that speak of shares can mean those of this class: they state none, or this one.
    /// </summary>
    internal static bool MaySpeakOf(string words, string designation)
    {
        var stated = Designations(InsiderHolderNames.Words(words));
        return stated.Count == 0
            || designation.Length == 0
            || designation.Split(' ').All(stated.Contains);
    }

    public static bool IsCommon(string securityTitle)
    {
        var title = InsiderHolderNames.Words(securityTitle);
        return !OtherInterest().IsMatch(title)
            && !(Depositary().IsMatch(title) && !DepositaryOverCommon().IsMatch(title))
            && !RightToShares().IsMatch(title);
    }

    [GeneratedRegex(
        @"\b(SPECIAL VOTING|PHANTOM|EQUIVALENTS?|APPRECIATION RIGHTS?|DEFERRED SHARES|PERFORMANCE SHARES|PREFERRED|PREFERENCE|PFD|PREF)\b"
    )]
    private static partial Regex OtherInterest();

    [GeneratedRegex(@"\b(?:CLASS|SERIES) ([A-Z0-9]{1,3})\b")]
    private static partial Regex Class();

    [GeneratedRegex(@"\bNON ?VOTING\b")]
    private static partial Regex NonVoting();

    [GeneratedRegex(@"\bDEPOSIT[AO]RY\b")]
    private static partial Regex Depositary();

    [GeneratedRegex(@"\b(AMERICAN|ADS|ADR|ORDINARY)\b")]
    private static partial Regex DepositaryOverCommon();

    [GeneratedRegex(
        @"\b(OPTIONS?|WARRANTS?|RIGHTS? TO (BUY|SELL)|NOTES?|DEBENTURES?|BONDS?|(STOCK|SHARE|RESTRICTED|PERFORMANCE|DEFERRED|EQUIVALENT|PHANTOM) UNITS?|RSUS?|PSUS?)\b"
    )]
    private static partial Regex RightToShares();
}
