using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Models;

public class FilingPresentationCheck
{
    public const int MaxAttempts = 5;

    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid DocumentId { get; set; }
    public virtual Document Document { get; set; }

    public Guid XbrlContentId { get; set; }
    public int RuleVersion { get; set; }
    public FilingPresentationVerdict Verdict { get; set; }
    public FilingPresentationReason? Reason { get; set; }

    // A replay can spend a try before it has a replacement for the last completed judgment.
    public int Attempts { get; set; }
    public int AttemptRuleVersion { get; set; }
    public Guid? AttemptXbrlContentId { get; set; }
    public DateTime? AttemptedAt { get; set; }
    public DateTime JudgedAt { get; set; }
    public int FactsJudged { get; set; }
    public int LabelsMatched { get; set; }
    public int DirectConflicts { get; set; }
    public int PropagatedWithheld { get; set; }
    public int SuspectedCount { get; set; }
}
