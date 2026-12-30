using Equibles.CorporateActions.Data.Models;

namespace Equibles.Prices.Mcp.Captures;

// What one GetDividendHistory answer showed, for McpResultCapture: the listing, the page of cash dividends
// returned newest first, the total matching count before paging, the active range and offset, and any notice
// for a retired ticker.
public sealed record DividendHistoryCapture(
    Guid ListingId,
    string Symbol,
    string Label,
    bool IsVenue,
    IReadOnlyList<CashDividend> Dividends,
    int TotalCount,
    int Offset,
    DateOnly? StartDate,
    DateOnly? EndDate,
    string RetiredNotice
);
