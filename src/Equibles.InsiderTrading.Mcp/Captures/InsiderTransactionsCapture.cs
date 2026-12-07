using Equibles.InsiderTrading.Mcp.Models;

namespace Equibles.InsiderTrading.Mcp.Captures;

// What one GetInsiderTransactions answer showed, for a card drawn beside it: the company, its rows
// newest first, and where they sit among the matching transactions. DayBefore and DayAfter are the
// trade days of the matching rows just before and just after the page, null past either end, so a
// card can tell whether the day at each end of the page continues beyond it.
public sealed record InsiderTransactionsCapture(
    string CompanyName,
    string Ticker,
    IReadOnlyList<InsiderTransactionRow> Rows,
    int Offset,
    int Total,
    DateOnly? DayBefore = null,
    DateOnly? DayAfter = null
);
