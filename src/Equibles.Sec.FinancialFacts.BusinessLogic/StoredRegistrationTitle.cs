using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Registrations;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Classifies a title read back from storage. <see cref="ListedSecurityClassifier.Classify"/> is for the whole
/// title of a filing just read; a stored "Common" may be the start of a longer title.
/// </summary>
public static class StoredRegistrationTitle
{
    /// <summary>
    /// The kind the stored title names. <paramref name="isReadInFull"/> says whether the row holding it is one
    /// of <see cref="BareCommonTitle.ReadInFull"/>; without that proof "Common" names no kind.
    /// </summary>
    public static ListedSecurityType Classify(string title, bool isReadInFull) =>
        BareCommonTitle.Is(title) && !isReadInFull
            ? ListedSecurityType.Other
            : ListedSecurityClassifier.Classify(title);

    /// <summary>The same for the title selected for a line; none names no kind.</summary>
    public static ListedSecurityType Classify(UsLineTitle line) =>
        line == null ? ListedSecurityType.Other : Classify(line.Title, line.IsReadInFull);

    /// <summary>
    /// Whether a stored title can still represent a competing common class when summing insider holdings.
    /// A newer, incomplete cover can leave a previously classified common title with an open kind.
    /// </summary>
    public static bool MayNameCommonClass(ListedSecurityType kind, string title) =>
        kind == ListedSecurityType.CommonShares
        || BareCommonTitle.Is(title)
        || kind == ListedSecurityType.Other
            && ListedSecurityClassifier.Classify(title) == ListedSecurityType.CommonShares;

    /// <summary>A pending title leaves a possible ownership class when independent identity permits one.</summary>
    public static bool CanHaveAnUnresolvedCommonClass(
        ListedSecurityType registrationType,
        EquitySecurityKind securityType
    ) =>
        registrationType == ListedSecurityType.Other
        && securityType
            is EquitySecurityKind.Unknown
                or EquitySecurityKind.OrdinaryShare
                or EquitySecurityKind.DepositaryReceipt
                or EquitySecurityKind.ClosedEndFund;
}
