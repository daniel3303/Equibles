namespace Equibles.GovernmentContracts.HostedService.Services;

/// <summary>What one fiscal year's reports say about one prime contractor and subcontractor pair.</summary>
internal sealed class SubcontractPairTotals
{
    public string PrimeName { get; set; }
    public string SubcontractorName { get; set; }
    public int ReportCount { get; set; }
    public DateOnly FirstActionDate { get; set; }
    public DateOnly LastActionDate { get; set; }
    public string LatestReportId { get; set; }
    public string LatestPrimeAwardKey { get; set; }
    public string LatestAwardingAgency { get; set; }
    public string LatestDescription { get; set; }
}
