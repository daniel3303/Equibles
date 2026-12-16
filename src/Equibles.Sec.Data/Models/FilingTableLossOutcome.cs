using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.Data.Models;

/// <summary>What comparing a filing's stored text with its retained original found.</summary>
public enum FilingTableLossOutcome
{
    /// <summary>The two hold the same tables, and the stored text nothing the original lacks.</summary>
    [Display(Name = "Clean")]
    Clean,

    /// <summary>The stored text lacks figures, headings, labels or scales the original's tables hold.</summary>
    [Display(Name = "Damaged")]
    Damaged,

    /// <summary>The two differ in a way that proves no loss, such as content only the stored text holds.</summary>
    [Display(Name = "Ambiguous")]
    Ambiguous,

    /// <summary>One of the two could not be read or is too large, so nothing is known.</summary>
    [Display(Name = "Not compared")]
    NotCompared,
}
