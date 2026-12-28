using Equibles.Data;

namespace Equibles.CommonStocks.BusinessLogic.Merge;

/// <summary>
/// A host's last check of an issuer merge, for a preview and an execution alike. Asked inside the merge's transaction,
/// after both issuers are locked and the governed figures are withdrawn, and before any row changes issuer. A request is
/// built before those locks, so a guard whose policy chose the withdrawals works them out again here and refuses a request
/// that no longer agrees. Each reason it returns refuses the merge, which rolls the withdrawals back too.
/// </summary>
public interface IEquityIssuerMergeGuard
{
    /// <param name="context">The merge's own context. Read only through it: another connection sees neither the
    /// withdrawals nor the locked state. A guard writes nothing and can be asked again when the merge is retried.</param>
    /// <param name="withdrawnFigures">Rows withdrawn from every report figure table.</param>
    Task<IReadOnlyList<string>> Refusals(
        EquiblesFinancialDbContext context,
        EquityIssuerMergeRequest request,
        int withdrawnFigures,
        CancellationToken cancellationToken
    );
}
