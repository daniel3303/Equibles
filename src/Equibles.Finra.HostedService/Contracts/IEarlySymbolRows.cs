using Equibles.CommonStocks.Data.Models;
using Equibles.Finra.HostedService.Models;

namespace Equibles.Finra.HostedService.Contracts;

/// <summary>One dataset's rows filed under a symbol before today's holder listed under it.</summary>
internal interface IEarlySymbolRows
{
    CompanySymbolDataset Dataset { get; }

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

    /// <summary>
    /// Sorts the rows in question under a company's reused symbol by whose they are proven to be and,
    /// when <paramref name="write"/> is set, moves the proven ones to the closed listing inside the
    /// caller's transaction. Every other row stays as it is.
    /// </summary>
    Task<List<PlacedSymbolRows>> Place(
        CompanySymbolRowPlan plan,
        bool write,
        CancellationToken cancellationToken
    );
}
