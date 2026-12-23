namespace Equibles.CommonStocks.Repositories.Models;

/// <summary>The first and last settlement days on which the SEC fails archive states a CUSIP.</summary>
public class CusipSettlementDates
{
    public string Cusip { get; set; }

    public DateOnly FirstSettledOn { get; set; }

    public DateOnly LastSettledOn { get; set; }
}
