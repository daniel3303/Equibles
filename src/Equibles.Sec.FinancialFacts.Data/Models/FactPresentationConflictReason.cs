using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.FinancialFacts.Data.Models;

public enum FactPresentationConflictReason
{
    [Display(Name = "Closed label cycle")]
    ClosedLabelCycle,

    [Display(Name = "Different occurrence labels")]
    DifferentOccurrenceLabels,

    [Display(Name = "Unverified label on proven member")]
    UnverifiedLabelOnProvenMember,

    [Display(Name = "Persisted value mismatch")]
    PersistedValueMismatch,
}
