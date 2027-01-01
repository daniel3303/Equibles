using System.ComponentModel.DataAnnotations;

namespace Equibles.Finra.HostedService.Models;

/// <summary>Why a retired listing gets no short-volume history under its symbol.</summary>
public enum RetiredShortVolumeRefusalReason
{
    [Display(Name = "Another retired listing of the symbol has no delisting date")]
    UndatedInactiveSibling,

    [Display(Name = "Another retired listing of the symbol was delisted the same day")]
    TiedDelistingDate,

    [Display(Name = "Another issuer stated the symbol through the delisting")]
    ConflictingIssuerEvidence,

    [Display(Name = "No date is left between the listing's start and its delisting")]
    EmptyAdmittedWindow,

    [Display(Name = "Another listing holds the symbol for the whole window")]
    SymbolHeldByAnotherListing,
}
