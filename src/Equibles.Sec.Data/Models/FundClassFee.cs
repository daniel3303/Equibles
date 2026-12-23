using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// The annual operating expenses one fund prospectus states for one share class. Every ratio is a
/// fraction of net assets as the filer tagged it (0.0387 is 3.87%), and a line the filer did not tag
/// is null, never zero. It describes the prospectus of its own date, not what a fund charges today.
/// </summary>
[Index(nameof(AccessionNumber), nameof(ClassId), IsUnique = true)]
[Index(nameof(ClassId), nameof(FilingDate))]
[Index(nameof(SeriesId))]
public class FundClassFee
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>SEC's share-class id, e.g. "C000033067": the only key a listing may join on.</summary>
    [Required]
    [MaxLength(10)]
    public string ClassId { get; set; }

    /// <summary>SEC's id of the series the class belongs to, e.g. "S000012125".</summary>
    [Required]
    [MaxLength(10)]
    public string SeriesId { get; set; }

    /// <summary>The class name in the filing's EDGAR header.</summary>
    [MaxLength(256)]
    public string ClassName { get; set; }

    /// <summary>
    /// The registrant's CIK without leading zeros; null when several registrants share the filing,
    /// because the data set does not say which of them owns the class.
    /// </summary>
    [MaxLength(16)]
    public string RegistrantCik { get; set; }

    [Required]
    [MaxLength(20)]
    public string AccessionNumber { get; set; }

    /// <summary>The EDGAR form, e.g. "485BPOS" or "497".</summary>
    [Required]
    [MaxLength(16)]
    public string FormType { get; set; }

    public DateOnly FilingDate { get; set; }

    /// <summary>
    /// The date on the prospectus; null when the filer tagged none. It can be later than the filing
    /// date, and a supplement repeats the date of the prospectus it amends.
    /// </summary>
    public DateOnly? ProspectusDate { get; set; }

    /// <summary>The effective date the filer tagged; null for most filings and never assumed.</summary>
    public DateOnly? EffectiveDate { get; set; }

    [Precision(12, 8)]
    public decimal? ManagementFee { get; set; }

    /// <summary>Distribution and service (12b-1) fees.</summary>
    [Precision(12, 8)]
    public decimal? DistributionFee { get; set; }

    /// <summary>Distribution or similar fees charged outside a 12b-1 plan.</summary>
    [Precision(12, 8)]
    public decimal? NonPlanDistributionFee { get; set; }

    [Precision(12, 8)]
    public decimal? OtherExpenses { get; set; }

    [Precision(12, 8)]
    public decimal? AcquiredFundFees { get; set; }

    /// <summary>Total annual fund operating expenses, before any waiver.</summary>
    [Precision(12, 8)]
    public decimal? TotalExpenses { get; set; }

    /// <summary>
    /// The fee waiver or reimbursement with the filer's own sign: most tag a reduction as a negative
    /// number, some as a positive one, and a recoupment is positive too.
    /// </summary>
    [Precision(12, 8)]
    public decimal? FeeWaiver { get; set; }

    /// <summary>
    /// Total annual fund operating expenses after the waiver, only where the filer states it.
    /// </summary>
    [Precision(12, 8)]
    public decimal? NetExpenses { get; set; }

    /// <summary>
    /// The day the waiver ends; null when none was tagged, or the tag holds words or several dates.
    /// </summary>
    public DateOnly? WaiverEndDate { get; set; }

    /// <summary>
    /// The decimal places the filer claims for the totals; null when it claims an exact value or none.
    /// SEC's data sets round every figure to four places (0.01%), so above four the stored figure is
    /// coarser than the prospectus, and null does not rule that out.
    /// </summary>
    public int? FiledDecimals { get; set; }

    /// <summary>Why no figure of this row may be shown; null for a usable row.</summary>
    public FundClassFeeSetAside? SetAside { get; set; }

    /// <summary>The data-set archive the row was read from, e.g. "2026-11_rr1.zip".</summary>
    [MaxLength(64)]
    public string DataSetFileName { get; set; }

    public DateTime ImportedAt { get; set; } = DateTime.UtcNow;
}
