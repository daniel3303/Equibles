using Equibles.CorporateActions.Data.Models;

namespace Equibles.CorporateActions.BusinessLogic;

/// <summary>
/// Decides which payments a capture writes, from what the listing holds while the capture keeps its issuer locked: no
/// other capture of the issuer can change the held rows before the admitted payments are saved.
/// </summary>
/// <param name="held">The listing's stored payments, for reading only.</param>
/// <param name="stated">The payments the capture accepted, one per ex-date and in the listing's currency.</param>
/// <returns>The payments of <paramref name="stated"/> to capture; anything else it returns is ignored.</returns>
public delegate Task<IReadOnlyCollection<CapturedDividend>> CashDividendAdmission(
    IReadOnlyCollection<CashDividend> held,
    IReadOnlyCollection<CapturedDividend> stated,
    CancellationToken cancellationToken
);
