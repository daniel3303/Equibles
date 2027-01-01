using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories.Models;

namespace Equibles.Holdings.BusinessLogic.Signals.Models;

/// <summary>A primary listing's signal row with its company, for market-wide rankings.</summary>
/// <param name="EquityListingId">
/// The primary listing where it is an exchange-traded product, whose name its issuer's may not be;
/// null for a company.
/// </param>
public sealed record StockSignalsRankingRow(
    StockQuarterlyHolderSignals Signals,
    string Ticker,
    string Name,
    Guid? EquityListingId = null
)
{
    public RankedSecurity Security => new(Signals.EquityIssuerId, EquityListingId);
}
