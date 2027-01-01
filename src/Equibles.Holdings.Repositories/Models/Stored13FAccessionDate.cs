namespace Equibles.Holdings.Repositories.Models;

/// <summary>
/// A stored 13F report date observed for an accession across holdings, filing rollups, or
/// recorded submissions, with whether the accession already holds stored position rows.
/// </summary>
public class Stored13FAccessionDate
{
    public string AccessionNumber { get; set; }

    public DateOnly ReportDate { get; set; }

    public bool HasStoredHoldings { get; set; }
}
