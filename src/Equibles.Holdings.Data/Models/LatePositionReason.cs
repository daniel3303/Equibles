using System.ComponentModel.DataAnnotations;

namespace Equibles.Holdings.Data.Models;

public enum LatePositionReason
{
    [Display(Name = "Incomplete evidence")]
    Pending,

    [Display(Name = "Quarter held")]
    Held,

    [Display(Name = "Unclear share basis")]
    UnitsUnclear,

    [Display(Name = "Off price")]
    OffPrice,

    [Display(Name = "Earlier off-price report")]
    Carried,

    [Display(Name = "Current price")]
    Fit,

    [Display(Name = "Prior quarter price")]
    Stale,

    [Display(Name = "Provisional price fit")]
    Provisional,

    [Display(Name = "Untested")]
    Untested,

    [Display(Name = "Already counted under the live number")]
    Duplicate,

    [Display(Name = "Other number of the same share")]
    Companion,

    [Display(Name = "Live price observation")]
    Reference,
}
