using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;

namespace Equibles.EquityMarkets.BusinessLogic.Directory;

// A venue's list of exchange-traded funds, commodities and notes, captured and reconciled apart from its share
// directory under its own source key, so neither list ever withdraws the other's listings.
public interface IExchangeTradedProductDirectorySource
{
    string SourceKey { get; }

    bool Supports(EquityMarket market);

    Task<EquityMarketDirectorySnapshot> CaptureProducts(
        EquityMarket market,
        CancellationToken cancellationToken
    );

    Task<EquityMarketDirectoryProduct> Resolve(
        EquityMarket market,
        EquityMarketDirectoryRow row,
        FirdsInstrumentRecord firds,
        CancellationToken cancellationToken
    );

    // The ISINs the source's last committed list names as exchange-traded commodities or notes. The FIRDS import keeps the
    // register's debt rows for these alone; empty for a source whose list makes no such statement.
    Task<IReadOnlyCollection<string>> GetCommodityAndNoteIsins(
        CancellationToken cancellationToken
    ) => Task.FromResult<IReadOnlyCollection<string>>([]);
}
