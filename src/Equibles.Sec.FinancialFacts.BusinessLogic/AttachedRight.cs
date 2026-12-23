using Equibles.CommonStocks.Data.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// A rights plan registers the right attached to each share under the share's own trading symbol, although
/// the right has no line of its own and trades only with the share. Only a cover that states both under one
/// symbol says so: a right that trades by itself is registered under a symbol no share has.
/// </summary>
public static class AttachedRight
{
    /// <summary>
    /// True when <paramref name="title"/> is a right and <paramref name="sameSymbolTitle"/>, registered under
    /// the same symbol by the same filing, is the share or unit it is attached to, which names the line.
    /// </summary>
    public static bool YieldsTo(string title, string sameSymbolTitle) =>
        ListedSecurityClassifier.Classify(title) == ListedSecurityType.Rights
        && ListedSecurityClassifier.Classify(sameSymbolTitle)
            is ListedSecurityType.CommonShares
                or ListedSecurityType.PreferredShares
                or ListedSecurityType.Units;
}
