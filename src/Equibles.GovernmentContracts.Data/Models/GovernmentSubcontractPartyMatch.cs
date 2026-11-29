using System.ComponentModel.DataAnnotations;

namespace Equibles.GovernmentContracts.Data.Models;

/// <summary>How a subaward party's identity named a listed company.</summary>
public enum GovernmentSubcontractPartyMatch
{
    [Display(Name = "No listed company")]
    None = 0,

    [Display(Name = "Its own name")]
    OwnName = 1,

    [Display(Name = "Its registered parent")]
    Parent = 2,
}
