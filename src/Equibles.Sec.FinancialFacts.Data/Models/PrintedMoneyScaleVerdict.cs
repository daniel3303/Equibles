using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.FinancialFacts.Data.Models;

/// <summary>What a report's printed units say about the scale of its money tags.</summary>
public enum PrintedMoneyScaleVerdict
{
    /// <summary>Nearly every figure is tagged at the scale its table prints.</summary>
    [Display(Name = "Agrees")]
    Agrees,

    /// <summary>
    /// Nearly every figure is tagged off its table's unit by one same factor of a thousand, a million or a billion.
    /// </summary>
    [Display(Name = "Contradicted")]
    Contradicted,

    /// <summary>The page does not say enough to judge the tags.</summary>
    [Display(Name = "Silent")]
    Silent,

    /// <summary>
    /// The figures under a unit neither nearly all agree nor nearly all differ by one factor. Some statements of the
    /// report can be wrong, so this is no agreement.
    /// </summary>
    [Display(Name = "Mixed")]
    Mixed,

    /// <summary>The report was not read to its end, so nothing is known.</summary>
    [Display(Name = "Not judged")]
    NotJudged,
}
