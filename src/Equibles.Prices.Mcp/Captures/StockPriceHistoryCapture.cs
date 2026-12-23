using Equibles.Prices.Data.Prices;

namespace Equibles.Prices.Mcp.Captures;

// What one GetStockPrices answer showed, for McpResultCapture: the bars oldest first (a daily bar is its own
// period), the requested range, how many bars that range holds when the answer kept only the newest, and the
// release note the caller was owed. RawCloses holds each shown daily bar's as-traded close where one is verified;
// it is null when the deployment records none or the bars are aggregated, and never changes what a bar's Close means.
public sealed record StockPriceHistoryCapture(
    StockPriceCaptureListing Listing,
    PriceBarInterval Interval,
    DateOnly Start,
    DateOnly End,
    int TotalInRange,
    IReadOnlyList<PriceBar> Bars,
    string HoldNote,
    IReadOnlyDictionary<DateOnly, decimal> RawCloses = null
);
