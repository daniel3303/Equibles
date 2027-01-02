using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.FinancialFacts.Data.Models;

public enum FactPresentationConflictStatus
{
    [Display(Name = "Presented")]
    Presented,

    [Display(Name = "Withheld")]
    Withheld,
}
