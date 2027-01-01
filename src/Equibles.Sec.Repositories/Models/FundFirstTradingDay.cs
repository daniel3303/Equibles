namespace Equibles.Sec.Repositories.Models;

/// <summary>
/// A fund listing with its first trading day, per <see cref="ReusedSymbolClaims.QueryFundFirstTradingDays"/>.
/// Public and unsealed because the proxy convention validates every type a SqlQuery materializes.
/// </summary>
public class FundFirstTradingDay
{
    public Guid EquityListingId { get; set; }

    public Guid EquityIssuerId { get; set; }

    public string Ticker { get; set; }

    public DateOnly FirstTradedOn { get; set; }
}
