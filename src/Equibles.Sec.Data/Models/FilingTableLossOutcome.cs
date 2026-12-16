using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.Data.Models;

/// <summary>What comparing a filing's stored text with its retained original found.</summary>
public enum FilingTableLossOutcome
{
    /// <summary>Every figure and column heading of the original's tables is in the stored text.</summary>
    [Display(Name = "Clean")]
    Clean,

    /// <summary>The stored text lacks figures, rows or headings the original's tables hold.</summary>
    [Display(Name = "Damaged")]
    Damaged,

    /// <summary>The two differ in a way that does not prove a loss.</summary>
    [Display(Name = "Ambiguous")]
    Ambiguous,

    /// <summary>One of the two could not be read, so nothing is known.</summary>
    [Display(Name = "Not compared")]
    NotCompared,
}
