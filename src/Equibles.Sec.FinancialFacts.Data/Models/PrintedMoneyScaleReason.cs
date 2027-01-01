using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.FinancialFacts.Data.Models;

/// <summary>
/// Why a report's verdict is <see cref="PrintedMoneyScaleVerdict.Silent"/> (the first three) or
/// <see cref="PrintedMoneyScaleVerdict.NotJudged"/> (the others).
/// </summary>
public enum PrintedMoneyScaleReason
{
    /// <summary>The report shows too few money figures.</summary>
    [Display(Name = "Few figures")]
    FewFigures,

    /// <summary>Too many figures stand under no unit, or under two.</summary>
    [Display(Name = "Few under a unit")]
    FewBound,

    /// <summary>One statement alone contradicts the tags, and a single heading can be a misprint.</summary>
    [Display(Name = "One statement")]
    OneStatement,

    /// <summary>The report is over the size the parser takes. Final.</summary>
    [Display(Name = "Too large")]
    TooLarge,

    /// <summary>Judging took longer than its limit. Final.</summary>
    [Display(Name = "Timed out")]
    TimedOut,

    /// <summary>The report could not be read, or the try did not finish. Tried again up to a ceiling.</summary>
    [Display(Name = "Unreadable")]
    Unreadable,
}
