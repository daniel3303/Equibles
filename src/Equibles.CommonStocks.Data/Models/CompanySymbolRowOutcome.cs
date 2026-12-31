using System.ComponentModel.DataAnnotations;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>
/// What becomes of a row stored under a reused symbol. The first three are proven to be the closed
/// company's; every other one is unresolved and stays exactly as it is.
/// </summary>
public enum CompanySymbolRowOutcome
{
    [Display(Name = "Moves to the closed listing")]
    Moves = 1,

    [Display(Name = "The closed listing already has the same figures")]
    IdenticalDuplicate = 2,

    [Display(Name = "The closed listing already has other figures, which stand")]
    ConflictingDuplicate = 3,

    [Display(Name = "Before the start, on a day no number covers")]
    NoNumber = 10,

    [Display(Name = "On a day several numbers cover")]
    SeveralNumbers = 11,

    [Display(Name = "Under a number that resolves to nobody")]
    UnknownNumber = 12,

    [Display(Name = "Under a number that proves no single closed listing")]
    UnprovenNumber = 13,

    [Display(Name = "A week only partly inside a proven number")]
    PartOfWeek = 14,

    [Display(Name = "Under a closed company's number, but the symbol has no start")]
    NoStart = 15,

    [Display(Name = "From the start on, before a number of the active company settled")]
    BetweenHolders = 16,

    [Display(Name = "The closed listing's own start refuses the day")]
    ClosedListingRefuses = 17,

    [Display(Name = "The closed listing's own start is not settled yet")]
    ClosedListingUndecided = 18,

    [Display(Name = "Another writer owns the row")]
    OtherWriter = 19,
}
