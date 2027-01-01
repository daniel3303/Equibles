using System.ComponentModel.DataAnnotations;

namespace Equibles.Holdings.Data.Models;

public enum Form13FAmendmentType
{
    /// <summary>Replaces the whole book filed before it.</summary>
    [Display(Name = "Restatement")]
    Restatement,

    /// <summary>Adds positions to the book filed before it.</summary>
    [Display(Name = "New holdings")]
    NewHoldings,
}
