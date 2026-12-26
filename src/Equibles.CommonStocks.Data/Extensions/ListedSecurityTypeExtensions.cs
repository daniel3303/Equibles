using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.Data.Extensions;

public static class ListedSecurityTypeExtensions
{
    // Kinds a filing positively classifies as not common equity; Unknown, Other and Units stay equity.
    public static bool IsNonEquity(this ListedSecurityType type) =>
        type
            is ListedSecurityType.PreferredShares
                or ListedSecurityType.DebtSecurities
                or ListedSecurityType.Warrants
                or ListedSecurityType.Rights;

    /// <summary>
    /// Whether the issuer's cover-page share count can never be this line's: the line is titled as something other
    /// than equity, or the issuer reports inside another company's filing and no 12(b) title of its own says the line
    /// is its common. Such an issuer lists preferred or debt while its parent holds the common.
    /// </summary>
    public static bool HasNoShareCount(this EquitySecurity security, EquityIssuer issuer) =>
        security.RegistrationType.IsNonEquity()
        || (
            security.RegistrationType != ListedSecurityType.CommonShares
            && issuer?.FilesAsCoRegistrant == true
        );
}
