using Equibles.Data;

namespace Equibles.CommonStocks.BusinessLogic.Merge;

/// <summary>
/// A host's own writes for the report figures an issuer merge withdrew, committed or rolled back with the merge. Called
/// inside the merge's transaction, once every <see cref="IEquityIssuerMergeGuard"/> accepted and before any row changes
/// issuer, and only when the merge withdrew at least one row. The merge can still refuse, fail or be cancelled after it.
/// <para>
/// A preview calls it too and rolls its writes back, and a transient failure can run the whole merge again, so a writer keeps
/// nothing between calls and has no effect outside the transaction.
/// </para>
/// </summary>
public interface IEquityIssuerMergeWriter
{
    /// <summary>Writes the host's own state. An exception stops the merge and rolls everything back.</summary>
    /// <param name="context">The merge's own context. A writer reads and saves only through it, never commits or rolls back,
    /// and saves its tracked changes itself: what it leaves unsaved is discarded. Both issuer rows are already locked, so
    /// it must not wait for a lock that another writer holds while it waits for an issuer row. It changes neither report
    /// figures nor the issuers.</param>
    /// <param name="request">The merge in progress. The retired issuer still holds the figures that were not withdrawn.</param>
    /// <param name="withdrawn">What this attempt deleted, one entry per table and accession, taken from the deletion itself.
    /// An accession listed here may have figures left, in a later period or in another table.</param>
    /// <param name="cancellationToken">Cancels the writes along with the merge.</param>
    Task Write(
        EquiblesFinancialDbContext context,
        EquityIssuerMergeRequest request,
        IReadOnlyList<EquityWithdrawnAccession> withdrawn,
        CancellationToken cancellationToken
    );
}
