using System.ComponentModel.DataAnnotations;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>Whether the numbers that replaced a CUSIP are known with their dates.</summary>
public enum LateCusipChainStatus
{
    [Display(Name = "Complete")]
    Complete = 1,

    /// <summary>One of the changes has no first settlement day that a source states.</summary>
    [Display(Name = "Gap")]
    Gap = 2,

    /// <summary>Two sources name different numbers or days.</summary>
    [Display(Name = "Disputed")]
    Disputed = 3,

    /// <summary>No proven verdict stands behind the number, and no chain was handed over with it.</summary>
    [Display(Name = "Unproven")]
    Unproven = 4,
}
