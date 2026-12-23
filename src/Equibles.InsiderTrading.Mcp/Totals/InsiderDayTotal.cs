using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.Mcp.Totals;

// One insider's prints of one side in one security on one day, every holding combined. Value and PricedShares cover the
// prints with a valid price only; Shares covers them all.
internal sealed record InsiderDayTotal(
    Guid InsiderOwnerId,
    string Insider,
    DateOnly Date,
    TransactionCode Code,
    string SecurityTitle,
    int Prints,
    int PricedPrints,
    decimal Shares,
    decimal PricedShares,
    ExactDollars Value,
    int PlanChecked,
    int PlanNotChecked
)
{
    public string Side => Code == TransactionCode.Purchase ? "Buy" : "Sell";

    public int PlanNotRecorded => Prints - PlanChecked - PlanNotChecked;
}
