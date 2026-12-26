using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.Data.Models;

/// <summary>Why a <see cref="FundClassFee"/> is kept but never shown.</summary>
public enum FundClassFeeSetAside
{
    /// <summary>One filing states two values for the same line of the same class.</summary>
    [Display(Name = "The filing states two values for one line")]
    ConflictingValues,

    /// <summary>Two filings of the same day and prospectus date state different totals.</summary>
    [Display(Name = "Two filings of the same date disagree")]
    ConflictingFilings,

    /// <summary>The filer tagged a percentage as a fraction (0.65 for 0.65%) in at least one line.</summary>
    [Display(Name = "The filed figures are not on one scale")]
    ImplausibleScale,
}
