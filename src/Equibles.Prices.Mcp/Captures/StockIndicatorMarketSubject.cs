using Equibles.Prices.Repositories.Technicals;

namespace Equibles.Prices.Mcp.Captures;

// The coin or currency pair a market's indicator answer read, in place of a stock listing. Volumes are the exact
// volumes of the capture's bars, whose own Volume is rounded to a whole unit; ServesVolume is false where the market's
// volume is not a market volume.
public sealed record StockIndicatorMarketSubject(
    string Market,
    string Symbol,
    string Title,
    string PriceUnit,
    string VolumeUnit,
    bool ServesVolume,
    TechnicalIndicatorSeriesTraits Traits,
    IReadOnlyList<decimal> Volumes
);
