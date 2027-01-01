using System.ComponentModel.DataAnnotations;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>Why a listing whose symbol a closed listing used too has no recorded start.</summary>
public enum CompanySymbolUnresolvedReason
{
    [Display(Name = "The fails archive names no number under the symbol")]
    NoNumber = 1,

    [Display(Name = "No number under the symbol is proven to be a closed company's")]
    NoProvenNumber = 2,

    [Display(Name = "The closed company has several US listings with the symbol")]
    SeveralClosedListings = 3,

    [Display(Name = "An old number shares its issuer part with the active company's")]
    SameIssuer = 4,

    [Display(Name = "One number settled on both sides of the start")]
    NumberOnBothSides = 5,

    [Display(Name = "The symbol is no longer a reused one, and dates are still owed")]
    NoLongerReused = 6,

    [Display(Name = "The active listing's first own day is not after the closed one's last")]
    Overlap = 7,
}
