using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.FinancialFacts.Data.Models;

public enum FactPresentationConflictKind
{
    [Display(Name = "Direct cycle")]
    DirectCycle,

    [Display(Name = "Contradictory occurrences")]
    ContradictoryOccurrences,

    [Display(Name = "Propagated unverified")]
    PropagatedUnverified,
}
