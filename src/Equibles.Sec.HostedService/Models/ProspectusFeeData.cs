namespace Equibles.Sec.HostedService.Models;

/// <summary>The fee table one prospectus filing tags for one share class.</summary>
public class ProspectusFeeData
{
    public string AccessionNumber { get; set; }
    public string FormType { get; set; }
    public DateOnly FilingDate { get; set; }

    /// <summary>The filer's CIK as filed; null when several registrants share the filing.</summary>
    public string Cik { get; set; }
    public string ClassId { get; set; }
    public string SeriesId { get; set; }

    /// <summary>
    /// False when no EDGAR header in the data set lists the class, so the series is the filer's own
    /// tag and must match what is already stored for the class.
    /// </summary>
    public bool IsSeriesProven { get; set; }
    public string ClassName { get; set; }
    public DateOnly? ProspectusDate { get; set; }
    public DateOnly? EffectiveDate { get; set; }
    public decimal? ManagementFee { get; set; }
    public decimal? DistributionFee { get; set; }
    public decimal? NonPlanDistributionFee { get; set; }
    public decimal? OtherExpenses { get; set; }
    public decimal? AcquiredFundFees { get; set; }
    public decimal? TotalExpenses { get; set; }
    public decimal? FeeWaiver { get; set; }
    public decimal? NetExpenses { get; set; }
    public DateOnly? WaiverEndDate { get; set; }
    public int? FiledDecimals { get; set; }
    public bool HasConflictingValues { get; set; }
}
