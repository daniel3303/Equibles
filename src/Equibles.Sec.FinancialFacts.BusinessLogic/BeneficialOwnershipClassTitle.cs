using System.Text.RegularExpressions;
using Equibles.CommonStocks.Data.Extensions;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Shared gate for whether a Schedule 13D/13G <c>securitiesClassTitle</c> names a single-class
/// common/ordinary equity class rather than a depositary receipt, non-equity security, or one
/// class of a multi-class issuer.
/// </summary>
public static class BeneficialOwnershipClassTitle
{
    private static readonly Regex CommonEquityPattern = new(
        @"\b(?:common\s+(?:stock|shares?|equity)|ordinary\s+shares?|capital\s+stock)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    // Rejects class/series qualifiers so a filing for Class A Common Stock never poses as the
    // entity total across all share classes.
    private static readonly Regex MultiClassPattern = new(
        @"\b(?:class\s+[a-z0-9]+|series\s+[a-z0-9]+|subordinate\s+voting|multiple\s+voting|super\s+voting|limited\s+voting|non[- ]?voting|tracking\s+stock|founder(?:'s|s)?\s+(?:common|shares?))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    public static bool IsEligibleSingleClassCommon(string securitiesClassTitle)
    {
        if (string.IsNullOrWhiteSpace(securitiesClassTitle))
            return false;

        var trimmed = securitiesClassTitle.Trim();
        if (ListedSecurityClassifier.IsAmericanDepositary(trimmed))
            return false;
        if (ListedSecurityClassifier.Classify(trimmed).IsNonEquity())
            return false;
        if (MultiClassPattern.IsMatch(trimmed))
            return false;

        return CommonEquityPattern.IsMatch(trimmed);
    }
}
