using System.ComponentModel.DataAnnotations;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>What shows that a number recorded under a company's former symbol belongs to another security.</summary>
public enum CusipWithdrawalProof
{
    [Display(Name = "A later user of the symbol")]
    LaterUser = 1,

    [Display(Name = "Ownership filings name another company")]
    OwnershipNamesOther = 2,

    [Display(Name = "Traded before the company's first report")]
    BeforeFirstReport = 3,

    /// <summary>Part of a proof holds: kept, and logged for a reader.</summary>
    [Display(Name = "In doubt")]
    InDoubt = 4,
}
