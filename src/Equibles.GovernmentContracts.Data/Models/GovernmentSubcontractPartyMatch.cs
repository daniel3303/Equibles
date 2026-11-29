using System.ComponentModel.DataAnnotations;

namespace Equibles.GovernmentContracts.Data.Models;

/// <summary>How a subaward party's identity named a listed company.</summary>
public enum GovernmentSubcontractPartyMatch
{
    [Display(Name = "No listed company")]
    None = 0,

    [Display(Name = "Its own name")]
    OwnName = 1,

    /// <summary>Its registered parent, which SAM names but no filing of the parent's confirms.</summary>
    [Display(Name = "Its registered parent")]
    Parent = 2,

    /// <summary>Its registered parent, whose newest annual report lists the party as a subsidiary.</summary>
    [Display(Name = "A subsidiary its parent lists")]
    ListedSubsidiary = 3,
}
