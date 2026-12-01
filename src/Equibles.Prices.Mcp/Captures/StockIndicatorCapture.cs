using Equibles.Prices.Data.Prices;

namespace Equibles.Prices.Mcp.Captures;

// What one technical-indicator answer showed, oldest first: the daily bars of the rows printed and, per indicator,
// the values printed on each bar. TotalInRange counts the rows the range held before maxResults cut it. An answer for
// another market (a coin, a currency pair) has Market set and Listing null.
public sealed record StockIndicatorCapture(
    StockPriceCaptureListing Listing,
    IReadOnlyList<PriceBar> Bars,
    IReadOnlyList<StockIndicatorCaptureSeries> Indicators,
    int TotalInRange,
    string HoldNote
)
{
    public StockIndicatorMarketSubject Market { get; init; }
}
