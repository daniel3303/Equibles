using System.ComponentModel.DataAnnotations;

namespace Equibles.Holdings.BusinessLogic.Ownership;

/// <summary>How a host's <see cref="HolderListStartupRead"/> ended; each one is complete.</summary>
public enum HolderListStartupOutcome
{
    [Display(Name = "Ran")]
    Ran,

    [Display(Name = "Skipped")]
    Skipped,

    [Display(Name = "Failed")]
    Failed,
}
