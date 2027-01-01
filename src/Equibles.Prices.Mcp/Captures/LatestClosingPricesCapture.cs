namespace Equibles.Prices.Mcp.Captures;

// What one GetLatestClosingPrices answer showed, for McpResultCapture: the resolved rows in rendered order,
// any not-found or invalid tickers in order, the release hold note when active, and how many tickers were
// omitted past the per-call cap.
public sealed record LatestClosingPricesCapture(
    IReadOnlyList<LatestClosingPriceRow> Rows,
    IReadOnlyList<string> UnresolvedTickers,
    string HoldNote,
    int UnreadCount
);
