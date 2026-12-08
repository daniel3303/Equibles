using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// One fiscal year of the issuer financials a Regulation Crowdfunding form states, in US dollars.
/// Each value is null when the form leaves it blank; a filer that reports a zero states 0.
/// </summary>
[Owned]
public class CrowdfundingFinancials
{
    public decimal? TotalAssets { get; set; }

    public decimal? Cash { get; set; }

    public decimal? AccountsReceivable { get; set; }

    public decimal? ShortTermDebt { get; set; }

    public decimal? LongTermDebt { get; set; }

    public decimal? Revenue { get; set; }

    public decimal? CostOfGoodsSold { get; set; }

    public decimal? TaxesPaid { get; set; }

    public decimal? NetIncome { get; set; }
}
