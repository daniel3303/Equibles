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
    /// <summary>
    /// Returns the reasons to stop this merge, or an empty list when the host permits it to proceed.
    /// </summary>
    /// <param name="context">The merge's own context. A guard reads through it to see the withdrawals and the locked
    /// state. It writes nothing and may run again if the transaction is retried.</param>
    /// <param name="request">The proposed merge and the withdrawal policy to check against the locked rows.</param>
    /// <param name="withdrawnFigures">The total number of rows withdrawn across all report figure tables.</param>
    /// <param name="cancellationToken">Cancels the check along with the merge.</param>
    Task<IReadOnlyList<string>> Refusals(
        EquiblesFinancialDbContext context,
        EquityIssuerMergeRequest request,
        int withdrawnFigures,
        CancellationToken cancellationToken
    );
}
