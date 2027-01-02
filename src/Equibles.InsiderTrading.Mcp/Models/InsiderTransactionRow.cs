using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.Mcp.Models;

// One row of a GetInsiderTransactions answer as printed, with the filed values behind its number cells and whether it
// is an open-market purchase or sale. Holding names the vehicle whose balance Owned After is, as its whole filing
// tells them apart (InsiderPositionBalances.Holdings), and is null for a direct holding or one the filing does not name.
// SecurityKind says which Form 4 table the row came from: a share row and a derivative row can carry one filed title
// and no vehicle, yet report separate balances.
public sealed record InsiderTransactionRow(
    DateOnly Date,
    DateOnly Filed,
    string Insider,
    string Role,
    string Type,
    bool OpenMarket,
    bool IsPurchase,
    decimal Shares,
    string SharesText,
    decimal Price,
    string PriceText,
    decimal Value,
    string ValueText,
    decimal OwnedAfter,
    string OwnedAfterText,
    string Security,
    string Ownership,
    string Plan,
    string Holding = null,
    InsiderSecurityKind SecurityKind = InsiderSecurityKind.Unknown
)
{
    /// <summary>The owner name on file, before display-name resolution.</summary>
    public string FiledInsiderName { get; init; } = Insider;
}
