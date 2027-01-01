using Equibles.Finra.HostedService.Models;

namespace Equibles.Finra.HostedService.Contracts;

/// <summary>One dataset's rows filed under a fund's symbol before the fund listed under it.</summary>
internal interface IEarlySymbolRows
{
    /// <summary>The confirmed fund starts with a row dated before them.</summary>
    Task<List<(Guid EquityListingId, string Ticker)>> WithEarlyRows(
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Sorts the early rows by the plan and, when <paramref name="write"/> is set, moves and deletes
    /// them inside the caller's transaction.
    /// </summary>
    Task<EarlySymbolRowCounts> Reconcile(
        FundSymbolRowPlan plan,
        bool write,
        CancellationToken cancellationToken
    );
}
