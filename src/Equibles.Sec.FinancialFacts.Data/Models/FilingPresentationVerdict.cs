using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.FinancialFacts.Data.Models;

public enum FilingPresentationVerdict
{
    [Display(Name = "Clean")]
    Clean,

    [Display(Name = "Conflicted")]
    Conflicted,

    [Display(Name = "Not judged")]
    NotJudged,
}
