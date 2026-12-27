namespace Equibles.Data;

/// <summary>
/// Optional scoped participant in a financial fact publication. All database work must use
/// the supplied context and its transaction. The execution strategy can repeat an attempt.
/// </summary>
public interface IFinancialFactWritePolicy
{
    /// <summary>
    /// Pure test of a consolidated concept (FactTaxonomy name and stored tag). No database
    /// access here. A withdrawal by predicate or a move can require participation unconditionally.
    /// </summary>
    bool Includes(string taxonomy, string tag);

    /// <summary>
    /// Acquire a transaction lock only. Called in ascending order for every affected issuer,
    /// before the writer changes rows. Defer dependent reads until all locks are held.
    /// </summary>
    Task LockIssuer(
        EquiblesFinancialDbContext db,
        Guid issuerId,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Reconcile and save dependent rows before commit. Reread the full affected issuers,
    /// including any retired id, as old periods and units can disappear.
    /// </summary>
    Task Reconcile(
        EquiblesFinancialDbContext db,
        IReadOnlyList<Guid> issuerIds,
        CancellationToken cancellationToken
    );
}
