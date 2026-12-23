using System.ComponentModel.DataAnnotations;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>Whether a number a company held under a former symbol is its main share's earlier number.</summary>
public enum CusipHandoverOutcome
{
    [Display(Name = "Proven")]
    Proven = 1,

    [Display(Name = "Refused")]
    Refused = 2,

    /// <summary>Unread or contradictory evidence. Judged again on later cycles, never acted on.</summary>
    [Display(Name = "Undecided")]
    Undecided = 3,
}
