using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.FinancialFacts.Data.Models;

public enum FilingPresentationReason
{
    [Display(Name = "No eligible facts")]
    NoEligibleFacts,

    [Display(Name = "Envelope too large")]
    EnvelopeTooLarge,

    [Display(Name = "Read failed")]
    ReadFailed,
}
