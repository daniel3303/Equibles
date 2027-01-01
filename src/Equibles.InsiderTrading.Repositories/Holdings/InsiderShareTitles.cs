using System.Text.RegularExpressions;

namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>
/// Whether a row of the actual-share table reports common shares. Filers also list preferred stock,
/// depositary shares over preferred stock, special voting shares and unvested units there, which are no part of the common
/// share count. The title is the filing's own statement of the class.
/// </summary>
public static partial class InsiderShareTitles
{
    public static bool IsCommon(string securityTitle)
    {
        var title = InsiderHolderNames.Words(securityTitle);
        return !Preferred().IsMatch(title)
            && !(Depositary().IsMatch(title) && !DepositaryOverCommon().IsMatch(title))
            && !RightToShares().IsMatch(title);
    }

    [GeneratedRegex(@"\b(SPECIAL VOTING|PREFERRED|PREFERENCE|PFD|PREF)\b")]
    private static partial Regex Preferred();

    [GeneratedRegex(@"\bDEPOSIT[AO]RY\b")]
    private static partial Regex Depositary();

    [GeneratedRegex(@"\b(AMERICAN|ADS|ADR|ORDINARY)\b")]
    private static partial Regex DepositaryOverCommon();

    [GeneratedRegex(
        @"\b(OPTIONS?|WARRANTS?|RIGHTS? TO (BUY|SELL)|NOTES?|DEBENTURES?|BONDS?|(STOCK|SHARE|RESTRICTED|PERFORMANCE|DEFERRED|EQUIVALENT|PHANTOM) UNITS?|RSUS?|PSUS?)\b"
    )]
    private static partial Regex RightToShares();
}
