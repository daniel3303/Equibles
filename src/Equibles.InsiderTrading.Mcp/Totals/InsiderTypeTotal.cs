using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.Mcp.Totals;

// Every matching transaction of one type in one kind of security, whoever made it. Value covers the priced ones only.
internal sealed record InsiderTypeTotal(
    TransactionCode Code,
    InsiderSecurityKind Kind,
    int Transactions,
    int Priced,
    int Insiders,
    ExactDollars Value
)
{
    // The trades InsiderDayTotal holds, insider by insider.
    public bool IsOpenMarket =>
        Kind == InsiderSecurityKind.NonDerivative
        && Code is TransactionCode.Purchase or TransactionCode.Sale;
}
