using System.ComponentModel.DataAnnotations;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>What ties an earlier number to the company that holds the main share today.</summary>
public enum CusipHandoverProof
{
    [Display(Name = "Traded under both symbols")]
    SameNumber = 1,

    [Display(Name = "Recorded as the company's own number")]
    OwnRecord = 2,

    [Display(Name = "Stated on the company's cover pages")]
    CoverPages = 3,

    [Display(Name = "Successor registration")]
    SuccessionNotice = 4,

    [Display(Name = "Named by ownership filings")]
    OwnershipFilings = 5,
}
