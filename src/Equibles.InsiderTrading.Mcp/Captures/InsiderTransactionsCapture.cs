using Equibles.InsiderTrading.Mcp.Models;

namespace Equibles.InsiderTrading.Mcp.Captures;

// What one GetInsiderTransactions answer showed, for a card drawn beside it: the company, its rows newest first, the
// matching row they start at and how many match. A page holds whole trade days; StartsMidDay and EndsMidDay mark a
// page that begins or ends inside a day longer than a page can finish.
public sealed record InsiderTransactionsCapture(
    string CompanyName,
    string Ticker,
    IReadOnlyList<InsiderTransactionRow> Rows,
    int Offset,
    int Total,
    bool StartsMidDay = false,
    bool EndsMidDay = false
)
{
    /// <summary>The issuer's original directory name.</summary>
    public string FiledCompanyName { get; init; } = CompanyName;
}
